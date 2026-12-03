using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// FALLING LIQUID TRADES HEAT WITH THE GAS IT FALLS THROUGH, and boils or freezes on the way
	/// down. For ALL falling liquid: vanilla drips and rain, condensation rain, a
	/// sprinkler's spray.
	///
	/// <b>WHERE FALLING LIQUID IS.</b> In one place. The sim keeps no particles: its
	/// <c>SpawnFallingLiquid</c> hands liquid to the game, and the game keeps it as
	/// <c>FallingWater</c> particles until each lands through <c>AddRemoveSubstance</c>. Vanilla
	/// moves a particle and trades nothing with the cells it crosses. This is a postfix on
	/// <c>FallingWater.UpdateParticles</c> that does.
	///
	/// <b>THE LAW IS STATIONEERS'.</b> Its liquid sits inside an atmosphere's <c>GasMixture</c>,
	/// whose <c>TotalEnergy</c> setter shares one temperature between every
	/// mole, liquid and gas. So, each frame, a particle reaches equilibrium with the gas of the
	/// cell it is in (as in Stationeers; the difference is that a particle is in transit, about
	/// 0.1-0.3 s per cell, where Stationeers' liquid stays in its room). <see cref="EquilibriumShare"/>
	/// scales the step; 1 is the MATCH.
	///
	/// <b>BOILING IN FLIGHT</b> is Stationeers' phase change for a liquid: the
	/// energy above the evaporation temperature at the gas's pressure, a tenth of it per 0.5 s
	/// tick, turns liquid to gas at the latent heat, as Stationeers does. The vapour (the element's
	/// <c>highTempTransition</c>) goes into the cell at the drop's temperature; the drop pays the
	/// latent heat out of its own sensible heat, and the gas pays whatever a drop that boils away
	/// entirely could not. The latent heat is the physical one (the framework's latent-heat registry).
	///
	/// <b>FREEZING IN FLIGHT</b> is ONI's own transition, done where the drop is. Below
	/// <c>lowTemp - </c><see cref="FreezeMarginK"/> (Klei's 3 K margin, sim/physics.h
	/// <c>TransitionCell</c>) the particle leaves the stream and becomes its
	/// <c>lowTempTransition</c> as a resource chunk (<c>Substance.SpawnResource</c>) at the
	/// particle's position, with <c>lowTempTransitionOreMassConversion</c> of it as
	/// <c>lowTempTransitionOreID</c> the way Klei's freeze splits it, germs shared by mass. The
	/// chunk falls under ONI's gravity and lands as debris. The latent heat of fusion goes to the
	/// cell's gas (Stationeers' phase change freezes too).
	///
	/// <b>THE ENERGY BOOKS.</b> ONI's sensible pool is the sum of m c T, referenced to 0 K, and that
	/// cannot hold a physical latent heat by itself (water at 374 K holds 1563 kJ/kg of it against
	/// a 2256 kJ/kg boil). The sim books its own transitions' energy jump separately
	/// (<c>NotePhaseChange</c>, the ledger's PhaseChangeKJ); this does the same in two counters
	/// beside it. <see cref="LatentKJ"/> is the latent heat moved into (+, freezing) or out of (-,
	/// boiling) the sensible pool; <see cref="PhaseJumpKJ"/> is the specific-heat mismatch,
	/// m (c_new - c_old) T, of the mass that changed phase at an unchanged temperature. So a
	/// closed volume's sum of m c T changes by its inflows plus those two. The grid itself keeps
	/// Klei's bit-exact transition with no latent heat (kept bit-exact with vanilla on purpose).
	///
	/// <b>THE VAPOUR NEEDS PROMOTE-AND-MIX.</b> Steam added into an oxygen cell is a blocked add,
	/// and vanilla's <c>AddIntoBlockedCell</c> deletes the smaller mass. So a flash happens only
	/// after <see cref="GasMixtureFacade.SetBlockedGasAddPolicy"/> has sent
	/// <see cref="GasMixtureFacade.BlockedGasAddPolicy.PromoteAndMix"/> (Mod 1 does, at game start);
	/// otherwise the drop keeps its heat, lands hot and boils where it lands, and the mass that
	/// would have flashed is counted in <see cref="FlashSkippedNoPolicyKg"/>.
	///
	/// <b>MESSAGES.</b> <c>Grid.Temperature</c> is the last sim frame and a queued message lands on
	/// the tick after it is sent, so every cell's change is held in a pending table that each later
	/// read includes, and sent once per sim tick (<c>Game.UnsafeSim200ms</c>): one energy message
	/// and at most one vapour add per touched cell. Sent changes stay in the
	/// reading until two sim ticks have passed. Each particle-cell exchange conserves exactly, so
	/// that timing can move how heat is shared out, never how much there is.
	///
	/// <b>MIXTURE GAS.</b> A promoted room keeps its gas in the mixture layer and its cells read
	/// Vacuum with no mass. Klei's <c>ModifyEnergy</c> refuses such a cell and deletes the heat, and
	/// on a vanilla gas cell that also holds mixture slots it prices the heat against the vanilla
	/// gas alone. When the SimDLL has it (<see cref="GasMixtureFacade.ModifyCellEnergyAvailable"/>) the
	/// heat goes through <see cref="GasMixtureFacade.ModifyCellEnergy"/>, priced against both
	/// layers, and a mixture-only cell trades like any other gas cell. Its vapour lands through
	/// the gas <c>AddRemoveSubstance</c>, which the sim mixes into a promoted cell with its own
	/// m c T. On an older SimDLL a mixture-only cell is skipped and counted in
	/// <see cref="MixtureSkippedTouches"/>.
	///
	/// <b>OPT-IN.</b> Off until <see cref="Enabled"/> is set after <see cref="Install"/>; Mod 2
	/// turns it on. A lockstep game must have it the same on every peer: it has no random draws,
	/// but it changes the grid's energy wherever anything falls.
	///
	/// Game thread only.
	/// </summary>
	public static class FallingLiquidExchange
	{
		/// <summary>Stationeers' atmospheric tick, s (GameManager <c>DefaultTickSpeedMs</c>).</summary>
		public const float StationeersTickSeconds = 0.5f;

		/// <summary>
		/// The share of the way to equilibrium a particle goes each frame. 1, the default, is
		/// Stationeers' one-temperature mixture; anything else is a deliberate change from it.
		/// </summary>
		public static float EquilibriumShare = 1f;

		/// <summary>
		/// The share of the energy above the evaporation temperature that boils per 0.5 s tick:
		/// the rate Stationeers' liquid phase change uses. Compounded to the
		/// frame's length.
		/// </summary>
		public static float EvaporationSharePerTick = 0.1f;

		/// <summary>How far below its <c>lowTemp</c> a drop must be to freeze: Klei's transition
		/// margin (the sim's <c>TransitionMargin</c> tunable, 3 K).</summary>
		public static float FreezeMarginK = 3f;

		private static bool installed;
		private static bool available;
		private static bool enabled;

		/// <summary>Whether <see cref="Install"/> has run.</summary>
		public static bool Installed => installed;

		/// <summary>Whether the particle walker was built. False if this game's
		/// <c>FallingWater</c> no longer has the fields it reads; the reason was logged.</summary>
		public static bool Available => available;

		/// <summary>On or off. Off by default; needs <see cref="Install"/> first.</summary>
		public static bool Enabled
		{
			get => enabled;
			set => enabled = value;
		}

		// ------------------------------------------------------------------ counters

		/// <summary>Sensible heat the gas gave falling liquid (negative: the liquid warmed the
		/// gas), kJ, since the last <see cref="ResetTotals"/>.</summary>
		public static double ExchangedKJ { get; private set; }

		/// <summary>Liquid that boiled in flight, kg.</summary>
		public static double FlashedKg { get; private set; }

		/// <summary>Liquid that froze in flight and became a resource chunk, kg.</summary>
		public static double FrozenInFlightKg { get; private set; }

		/// <summary>Latent heat moved into the sensible pool by in-flight phase change, kJ:
		/// negative for boiling, positive for freezing.</summary>
		public static double LatentKJ { get; private set; }

		/// <summary>The specific-heat mismatch of the mass that changed phase in flight, kJ: the
		/// sum of m (c_new - c_old) T. Booked the way the sim books Klei's own jump.</summary>
		public static double PhaseJumpKJ { get; private set; }

		/// <summary>Liquid that would have boiled in flight but did not, because promote-and-mix
		/// had not been sent, kg.</summary>
		public static double FlashSkippedNoPolicyKg { get; private set; }

		/// <summary>Energy a gas cell's message would have pushed outside the sim's temperature
		/// range, so the sim could refuse it, kJ. Zero unless a cell sits at a limit.</summary>
		public static double ClampedKJ { get; private set; }

		/// <summary>
		/// Sensible heat the physical-request cap withheld, kJ, since the last
		/// <see cref="ResetTotals"/>: what the forecast gas temperature asked for beyond what the
		/// cell really held (see the cap in the particle visit). Reported, not judged.
		/// </summary>
		public static double CappedKJ { get; private set; }

		/// <summary>
		/// Latent heat of vaporisation the gas was NOT asked for, kJ, since the last
		/// <see cref="ResetTotals"/>: when a drop boiling away completely would have the gas pay more
		/// latent heat than it holds above the evaporation temperature, only part of the drop boils
		/// and the rest stays liquid at that temperature (the boil cap).
		/// </summary>
		public static double BoilCappedKJ { get; private set; }

		/// <summary>The part of <see cref="CappedKJ"/> withheld from drops COLDER than the cell's
		/// real temperature, kJ (diagnostic split, log-only).</summary>
		public static double CappedColderKJ { get; private set; }

		/// <summary>The part of <see cref="CappedKJ"/> withheld from drops at or above the cell's
		/// real temperature, kJ (diagnostic split, log-only).</summary>
		public static double CappedHotterKJ { get; private set; }

		/// <summary>The largest gap between a capped cell's real temperature and its forecast,
		/// <c>GridT - tg</c>, K, since the last <see cref="ResetTotals"/>; negative when the
		/// forecast ran hotter. Diagnostic, log-only.</summary>
		public static double MaxCappedGapK { get; private set; }


		/// <summary>
		/// Exchanges that, after the cap, still run against the direction of the cell's REAL
		/// temperature (a drop warmer than the gas taking heat from it, or a colder one giving it).
		/// Zero by construction; a tripwire a rig can check.
		/// </summary>
		public static long ReverseRequests { get; private set; }

		/// <summary>Energy messages sent (<c>ModifyEnergy</c>, or
		/// <see cref="GasMixtureFacade.ModifyCellEnergy"/> where the SimDLL has it).</summary>
		public static long EnergyMessages { get; private set; }

		/// <summary>Cell reads that found gas only in the mixture layer (the cell reads Vacuum, or its
		/// old gas element at zero mass) and traded with it, since the last <see cref="ResetTotals"/>.
		/// One per cell per frame.</summary>
		public static long MixtureTouches { get; private set; }

		/// <summary>Cell reads that found gas only in the mixture layer and skipped it, because the
		/// SimDLL has no <see cref="GasMixtureFacade.ModifyCellEnergy"/> (an older one) or the
		/// mixture's temperature could not be read (<see cref="GasMixtureFacade.TryGetTemperature"/>).</summary>
		public static long MixtureSkippedTouches { get; private set; }

		/// <summary>Vapour adds sent.</summary>
		public static long VapourMessages { get; private set; }

		/// <summary>Milliseconds the last frame's walk took.</summary>
		public static double LastFrameMs { get; private set; }

		/// <summary>Particles the last frame's walk visited.</summary>
		public static int LastFrameParticles { get; private set; }

		/// <summary>The slowest frame since the last <see cref="ResetTotals"/>, ms.</summary>
		public static double MaxFrameMs { get; private set; }

		/// <summary>Particles in the frame that was the slowest.</summary>
		public static int MaxFrameParticles { get; private set; }

		/// <summary>The most particles in one frame since the last <see cref="ResetTotals"/>.</summary>
		public static int PeakParticles { get; private set; }

		/// <summary>Frames walked since the last <see cref="ResetTotals"/>.</summary>
		public static long FramesWalked { get; private set; }

		/// <summary>Total walk time since the last <see cref="ResetTotals"/>, ms.</summary>
		public static double TotalWalkMs { get; private set; }

		/// <summary>Zeroes every counter (the pending table is untouched, it is not a counter).</summary>
		public static void ResetTotals()
		{
			ExchangedKJ = 0.0;
			FlashedKg = 0.0;
			FrozenInFlightKg = 0.0;
			LatentKJ = 0.0;
			PhaseJumpKJ = 0.0;
			FlashSkippedNoPolicyKg = 0.0;
			ClampedKJ = 0.0;
			CappedKJ = 0.0;
			BoilCappedKJ = 0.0;
			CappedColderKJ = 0.0;
			CappedHotterKJ = 0.0;
			MaxCappedGapK = 0.0;
			ReverseRequests = 0;
			EnergyMessages = 0;
			MixtureTouches = 0;
			MixtureSkippedTouches = 0;
			VapourMessages = 0;
			MaxFrameMs = 0.0;
			MaxFrameParticles = 0;
			PeakParticles = 0;
			FramesWalked = 0;
			TotalWalkMs = 0.0;
		}

		/// <summary>
		/// Energy this class has taken from (negative) or given to gas cells that the sim has not
		/// been sent yet, or that it sent and the cell's reading does not show yet, kJ, summed over
		/// every cell: the last sim tick's send for a cell read from the live mixture, the last two
		/// ticks' for a cell read from the published vanilla grid (see SimTickPostfix).
		/// A ledger read in the middle of a run adds this to the grid to see the whole.
		/// </summary>
		public static double PendingGasKJ
		{
			get
			{
				double sum = 0.0;
				foreach (CellState s in cells.Values)
				{
					sum += s.PendingKJ + s.UnlandedKJ;
				}
				return sum;
			}
		}

		/// <summary>Vapour waiting for its add, or sent and not yet in the cell's reading, kg.</summary>
		public static double PendingVapourKg
		{
			get
			{
				double sum = 0.0;
				foreach (CellState s in cells.Values)
				{
					sum += s.VapourKg + s.UnlandedVapourKg;
				}
				return sum;
			}
		}

		/// <summary>
		/// Mass of falling liquid in the air right now, kg, over the particles whose cell
		/// <paramref name="cellFilter"/> accepts (all of them if null). Works with the exchange
		/// on or off. What a rig adds to its ledger so mass closes with particles mid-air.
		/// </summary>
		public static double InFlightKg(Func<int, bool> cellFilter = null)
		{
			FallingWater fw = FallingWater.instance;
			if (!available || fw == null)
			{
				return 0.0;
			}
			censusFilter = cellFilter;
			censusKg = 0.0;
			censusKJ = 0.0;
			census = true;
			try
			{
				walker(fw, 0f);
			}
			finally
			{
				census = false;
				censusFilter = null;
			}
			return censusKg;
		}

		/// <summary>
		/// Sum of m c T over the falling liquid in the air right now, kJ, over the particles whose
		/// cell <paramref name="cellFilter"/> accepts. Read in the same walk as
		/// <see cref="InFlightKg"/>; this returns the energy that walk saw.
		/// </summary>
		public static double InFlightKJ(Func<int, bool> cellFilter = null)
		{
			InFlightKg(cellFilter);
			return censusKJ;
		}

		// ------------------------------------------------------------------ install

		/// <summary>
		/// Patches <c>FallingWater.UpdateParticles</c> (the walk), subscribes the flush to
		/// <see cref="SimTick.After200ms"/> (<c>Game.UnsafeSim200ms</c>) and builds the walker. Idempotent. Does not turn the exchange on.
		/// </summary>
		public static void Install(Harmony harmony)
		{
			if (installed)
			{
				return;
			}
			installed = true;
			available = BuildWalker();
			if (!available)
			{
				return;
			}
			// Declared in the patch table.
			PatchTable.Declare(harmony.Id, typeof(FallingWater), "UpdateParticles", null, PatchKind.Postfix,
				typeof(FallingLiquidExchange), nameof(UpdateParticlesPostfix));
			// The flush runs on the fw's one Game.UnsafeSim200ms hook instead of a patch of its
			// own. Subscribing here applies that hook's patch at this point in mod loading if nobody
			// has yet.
			SimTick.After200ms += dt => SimTickPostfix();
		}

		// ------------------------------------------------------------------ the walker
		//
		// FallingWater keeps its particles as two private Lists of private structs
		// (ParticlePhysics, ParticleProperties). Neither type can be named from here, and
		// reflection per particle per frame would cost more than the physics. So one method is
		// emitted at install, owned by FallingWater so it may read its private members, that walks
		// both lists and hands each particle's fields to Visit by reference:
		//
		//   for (i = 0; i < min(props.Count, physics.Count); i++) {
		//     ph = physics[i]; p = props[i];
		//     if (Visit(i, ph.position, p.elementIdx, p.diseaseIdx, p.diseaseCount,
		//               ref p.mass, ref p.temperature, dt) == 1) props[i] = p;
		//   }

		private static Action<FallingWater, float> walker;
		private static MethodInfo removeParticle;
		private static FieldInfo physicsField;

		private static bool BuildWalker()
		{
			try
			{
				Type props = AccessTools.Inner(typeof(FallingWater), "ParticleProperties");
				Type phys = AccessTools.Inner(typeof(FallingWater), "ParticlePhysics");
				FieldInfo propsField = AccessTools.Field(typeof(FallingWater), "particleProperties");
				physicsField = AccessTools.Field(typeof(FallingWater), "physics");
				removeParticle = AccessTools.Method(typeof(FallingWater), "RemoveParticle");
				if (props == null || phys == null || propsField == null || physicsField == null
					|| removeParticle == null)
				{
					FrameworkLog.Warn("FallingLiquidExchange: FallingWater no longer has the members "
						+ "it reads (ParticleProperties, ParticlePhysics, particleProperties, physics, "
						+ "RemoveParticle); falling liquid will not trade heat.");
					return false;
				}
				Type propsList = typeof(List<>).MakeGenericType(props);
				Type physList = typeof(List<>).MakeGenericType(phys);
				MethodInfo propsCount = propsList.GetProperty("Count").GetGetMethod();
				MethodInfo physCount = physList.GetProperty("Count").GetGetMethod();
				MethodInfo propsGet = propsList.GetMethod("get_Item");
				MethodInfo propsSet = propsList.GetMethod("set_Item");
				MethodInfo physGet = physList.GetMethod("get_Item");
				FieldInfo fPosition = AccessTools.Field(phys, "position");
				FieldInfo fElement = AccessTools.Field(props, "elementIdx");
				FieldInfo fDisease = AccessTools.Field(props, "diseaseIdx");
				FieldInfo fGerms = AccessTools.Field(props, "diseaseCount");
				FieldInfo fMass = AccessTools.Field(props, "mass");
				FieldInfo fTemperature = AccessTools.Field(props, "temperature");
				MethodInfo visit = AccessTools.Method(typeof(FallingLiquidExchange), nameof(Visit));
				MethodInfo min = AccessTools.Method(typeof(Math), "Min", new[] { typeof(int), typeof(int) });
				if (fPosition == null || fElement == null || fDisease == null || fGerms == null
					|| fMass == null || fTemperature == null || visit == null || min == null)
				{
					FrameworkLog.Warn("FallingLiquidExchange: a FallingWater particle field is "
						+ "missing; falling liquid will not trade heat.");
					return false;
				}

				var dm = new DynamicMethod("FallingLiquidExchange_Walk", typeof(void),
					new[] { typeof(FallingWater), typeof(float) }, typeof(FallingWater), true);
				ILGenerator il = dm.GetILGenerator();
				LocalBuilder lProps = il.DeclareLocal(propsList);
				LocalBuilder lPhys = il.DeclareLocal(physList);
				LocalBuilder lN = il.DeclareLocal(typeof(int));
				LocalBuilder lI = il.DeclareLocal(typeof(int));
				LocalBuilder lP = il.DeclareLocal(props);
				LocalBuilder lPh = il.DeclareLocal(phys);
				Label loop = il.DefineLabel();
				Label next = il.DefineLabel();
				Label cond = il.DefineLabel();

				il.Emit(OpCodes.Ldarg_0);
				il.Emit(OpCodes.Ldfld, propsField);
				il.Emit(OpCodes.Stloc, lProps);
				il.Emit(OpCodes.Ldarg_0);
				il.Emit(OpCodes.Ldfld, physicsField);
				il.Emit(OpCodes.Stloc, lPhys);
				il.Emit(OpCodes.Ldloc, lProps);
				il.Emit(OpCodes.Callvirt, propsCount);
				il.Emit(OpCodes.Ldloc, lPhys);
				il.Emit(OpCodes.Callvirt, physCount);
				il.Emit(OpCodes.Call, min);
				il.Emit(OpCodes.Stloc, lN);
				il.Emit(OpCodes.Ldc_I4_0);
				il.Emit(OpCodes.Stloc, lI);
				il.Emit(OpCodes.Br, cond);

				il.MarkLabel(loop);
				il.Emit(OpCodes.Ldloc, lPhys);
				il.Emit(OpCodes.Ldloc, lI);
				il.Emit(OpCodes.Callvirt, physGet);
				il.Emit(OpCodes.Stloc, lPh);
				il.Emit(OpCodes.Ldloc, lProps);
				il.Emit(OpCodes.Ldloc, lI);
				il.Emit(OpCodes.Callvirt, propsGet);
				il.Emit(OpCodes.Stloc, lP);

				il.Emit(OpCodes.Ldloc, lI);
				il.Emit(OpCodes.Ldloca, lPh);
				il.Emit(OpCodes.Ldfld, fPosition);
				il.Emit(OpCodes.Ldloca, lP);
				il.Emit(OpCodes.Ldfld, fElement);
				il.Emit(OpCodes.Ldloca, lP);
				il.Emit(OpCodes.Ldfld, fDisease);
				il.Emit(OpCodes.Ldloca, lP);
				il.Emit(OpCodes.Ldfld, fGerms);
				il.Emit(OpCodes.Ldloca, lP);
				il.Emit(OpCodes.Ldflda, fMass);
				il.Emit(OpCodes.Ldloca, lP);
				il.Emit(OpCodes.Ldflda, fTemperature);
				il.Emit(OpCodes.Ldarg_1);
				il.Emit(OpCodes.Call, visit);
				il.Emit(OpCodes.Ldc_I4_1);
				il.Emit(OpCodes.Bne_Un, next);
				il.Emit(OpCodes.Ldloc, lProps);
				il.Emit(OpCodes.Ldloc, lI);
				il.Emit(OpCodes.Ldloc, lP);
				il.Emit(OpCodes.Callvirt, propsSet);

				il.MarkLabel(next);
				il.Emit(OpCodes.Ldloc, lI);
				il.Emit(OpCodes.Ldc_I4_1);
				il.Emit(OpCodes.Add);
				il.Emit(OpCodes.Stloc, lI);
				il.MarkLabel(cond);
				il.Emit(OpCodes.Ldloc, lI);
				il.Emit(OpCodes.Ldloc, lN);
				il.Emit(OpCodes.Blt, loop);
				il.Emit(OpCodes.Ret);

				walker = (Action<FallingWater, float>)dm.CreateDelegate(typeof(Action<FallingWater, float>));
				return true;
			}
			catch (Exception e)
			{
				FrameworkLog.Warn("FallingLiquidExchange: could not build the particle walker ("
					+ e.GetType().Name + ": " + e.Message + "); falling liquid will not trade heat.");
				return false;
			}
		}

		// ------------------------------------------------------------------ per frame

		private const int Untouched = 0;
		private const int WriteBack = 1;
		private const int Removed = 2;

		private static bool census;
		private static Func<int, bool> censusFilter;
		private static double censusKg;
		private static double censusKJ;

		private static float frameDt;
		private static double evaporationShare;
		private static int frameStamp;
		private static bool policySent;
		private static readonly List<int> removals = new List<int>();
		private static readonly object[] removeArgs = new object[2];
		private static readonly Stopwatch stopwatch = new Stopwatch();

		private static void UpdateParticlesPostfix(FallingWater __instance, float dt)
		{
			if (!enabled || !available || dt <= 0f || __instance == null)
			{
				return;
			}
			stopwatch.Restart();
			frameDt = dt;
			frameStamp++;
			evaporationShare = 1.0 - Math.Pow(1.0 - Mathf.Clamp01(EvaporationSharePerTick),
				dt / StationeersTickSeconds);
			policySent = GasMixtureFacade.BlockedGasAddPolicySent
				== GasMixtureFacade.BlockedGasAddPolicy.PromoteAndMix;
			removals.Clear();
			visited = 0;
			walker(__instance, dt);
			if (removals.Count > 0)
			{
				RemoveFrozen(__instance);
			}
			stopwatch.Stop();
			double ms = stopwatch.Elapsed.TotalMilliseconds;
			LastFrameMs = ms;
			LastFrameParticles = visited;
			FramesWalked++;
			TotalWalkMs += ms;
			if (ms > MaxFrameMs)
			{
				MaxFrameMs = ms;
				MaxFrameParticles = visited;
			}
			if (visited > PeakParticles)
			{
				PeakParticles = visited;
			}
		}

		private static int visited;

		// RemoveParticle swaps the last particle into the hole, so removing from the highest index
		// down never moves a particle still waiting to be removed.
		private static void RemoveFrozen(FallingWater fw)
		{
			removals.Sort();
			var list = (System.Collections.IList)physicsField.GetValue(fw);
			for (int k = removals.Count - 1; k >= 0; k--)
			{
				int idx = removals[k];
				int count = list.Count;
				if (idx < 0 || idx >= count)
				{
					continue;
				}
				removeArgs[0] = idx;
				removeArgs[1] = count;
				removeParticle.Invoke(fw, removeArgs);
			}
			removals.Clear();
		}

		/// <summary>One particle. Called by the emitted walker; not for anything else.</summary>
		private static int Visit(int index, Vector2 position, ushort elementIdx, byte diseaseIdx,
			int diseaseCount, ref float mass, ref float temperature, float dt)
		{
			int cell = Grid.PosToCell(position);
			if (census)
			{
				if (mass > 0f && (censusFilter == null || (Grid.IsValidCell(cell) && censusFilter(cell))))
				{
					censusKg += mass;
					if (elementIdx < ElementLoader.elements.Count)
					{
						censusKJ += mass * (double)ElementLoader.elements[elementIdx].specificHeatCapacity
							* temperature;
					}
				}
				return Untouched;
			}
			visited++;
			if (!Grid.IsValidCell(cell) || !(mass > 0f) || elementIdx >= ElementLoader.elements.Count)
			{
				return Untouched;
			}
			Element drop = ElementLoader.elements[elementIdx];
			if (!drop.IsLiquid || !(drop.specificHeatCapacity > 0f))
			{
				return Untouched;
			}
			CellState s = Touch(cell);
			if (s == null)
			{
				return Untouched;
			}

			// ---- sensible heat: toward one temperature with the cell's gas
			double m = mass;
			double cl = drop.specificHeatCapacity;
			double cd = m * cl;
			double tg = s.EffectiveTemperature;
			double td = temperature;
			double teq = (cd * td + s.GasC * tg) / (cd + s.GasC);
			double tdNew = td + Mathf.Clamp01(EquilibriumShare) * (teq - td);
			double q = cd * (tdNew - td);

			// ---- the physical request: the forecast above only LIMITS
			// The forecast (GridT plus what this cell is owed and was sent) keeps ten drops in one
			// frame from each heating the cell as if it were still cold. It never sets the direction:
			// that comes from the cell's REAL temperature, and the size is capped at the distance to
			// equilibrium with the gas as it really is -- Stationeers' rule for any two bodies
			// (GasMixture.TransferEnergyTo: equilibrium from the current energies,
			// |transfer| clamped to the distance to it, sign kept). So a drop warmer than the gas only
			// warms it, and a colder one is never paid more than the gas holds above it, net of the
			// cooling this cell already owes. Before this, a ~266 K drop beside 100 K gas forecast at
			// 298 K warmed itself and booked cooling the cell did not have (SPRINKLER 140046: ONIZ
			// clamp -386.4 kJ, handed -431.3 kJ, 1.46 kg of the cold column's oxygen condensed).
			double k = cd * s.GasC / (cd + s.GasC);
			double owed = s.PendingKJ + s.UnlandedKJ;
			double qLo, qHi;
			if (td >= s.GridT)
			{
				qLo = k * (s.GridT - td);
				qHi = 0.0;
			}
			else
			{
				qLo = 0.0;
				qHi = Math.Max(0.0, k * (s.GridT + Math.Min(0.0, owed) / s.GasC - td));
			}
			double qc = q < qLo ? qLo : q > qHi ? qHi : q;
			if (qc != q)
			{
				double cut = Math.Abs(q - qc);
				CappedKJ += cut;
				if (td < s.GridT)
				{
					CappedColderKJ += cut;
				}
				else
				{
					CappedHotterKJ += cut;
				}
				double gap = s.GridT - tg;
				if (Math.Abs(gap) > Math.Abs(MaxCappedGapK))
				{
					MaxCappedGapK = gap;
				}
			}
			if ((td > s.GridT && qc > 0.0) || (td < s.GridT && qc < 0.0))
			{
				ReverseRequests++;
			}
			q = qc;
			tdNew = td + q / cd;
			s.PendingKJ -= q;
			ExchangedKJ += q;
			td = tdNew;

			// ---- freezing: ONI's transition, in the air
			Element frozen = drop.lowTempTransition;
			if (frozen != null && frozen.IsSolid && td < drop.lowTemp - FreezeMarginK)
			{
				Freeze(s, index, position, drop, frozen, m, td, diseaseIdx, diseaseCount);
				return Removed;
			}

			// ---- boiling: Stationeers' liquid phase change
			Element vapour = drop.highTempTransition;
			if (vapour != null && vapour.IsGas && vapour.specificHeatCapacity > 0f)
			{
				double tevap = EvaporationTemperature(drop, s.PressurePa);
				if (td > tevap && MaterialPropertyRegistry.TryGetLatentHeatOfVaporizationJPerKg(vapour.id,
						out float latentJ) && latentJ > 0f)
				{
					double l = latentJ / 1000.0;
					double e = cd * (td - tevap) * evaporationShare;
					double mv = Math.Min(m, e / l);

					// ---- the boil cap: a drop that boils away completely has the
					// gas pay the latent heat, and the gas can pay only what it really holds above the
					// evaporation temperature, net of the cooling it already owes -- Stationeers' own
					// rule, which will not evaporate an atmosphere down to 0 K. Past that, only part of the
					// drop boils: x kg such that x*l = (the gas's share) + (the drop's own heat above
					// tevap, released as the rest cools to tevap), and the rest stays liquid at tevap.
					// Before this the debit was unbounded, and a thin hot cell's forecast went below
					// 0 K (49.9 kJ clamped in one sprinkler test).
					bool boilCapped = false;
					double gasPays = 0.0;
					if (mv > 0.0 && policySent && m - mv <= 1e-6)
					{
						double owedNow = s.PendingKJ + s.UnlandedKJ;
						double gasHolds = Math.Max(0.0,
							s.GasC * (s.GridT + Math.Min(0.0, owedNow) / s.GasC - tevap));
						if (mv * l > gasHolds)
						{
							double dT = Math.Max(0.0, td - tevap);
							double x = (gasHolds + m * cl * dT) / (l + cl * dT);
							BoilCappedKJ += mv * l - gasHolds;
							mv = Math.Max(0.0, Math.Min(m, x));
							gasPays = gasHolds;
							boilCapped = true;
						}
					}
					if (mv > 0.0 && !policySent)
					{
						FlashSkippedNoPolicyKg += mv;
					}
					else if (mv > 0.0)
					{
						double cg = vapour.specificHeatCapacity;
						AddVapour(s, vapour, mv, td);
						FlashedKg += mv;
						LatentKJ -= mv * l;
						PhaseJumpKJ += mv * (cg - cl) * td;
						double left = m - mv;
						if (boilCapped && left > 1e-6)
						{
							// Capped: the gas pays its share, the rest of the drop pays the remainder of the
							// latent heat by cooling to tevap, and stays liquid there.
							s.PendingKJ -= gasPays;
							td = tevap;
							m = left;
						}
						else if (left <= 1e-6)
						{
							// All of it went: the drop could only pay what it had above the
							// evaporation temperature, and the gas pays the rest of the latent
							// heat, as Stationeers' shared atmosphere does.
							s.PendingKJ -= mv * l;
							mass = 0f;
							removals.Add(index);
							return Removed;
						}
						else
						{
							td -= mv * l / (left * cl);
							m = left;
						}
					}
				}
			}

			mass = (float)m;
			temperature = (float)td;
			return WriteBack;
		}

		private static double EvaporationTemperature(Element drop, float pressurePa)
		{
			if (pressurePa > 0f && GasMixtureFacade.TryGetEvaporationTemperatureClampedK(drop.id,
					pressurePa, out float k) && k > 0f)
			{
				return k;
			}
			return drop.highTemp;
		}

		// Klei's freeze, in the air. The main product is lowTempTransition; a transition ore takes
		// its share of the mass and its share of the germs (sim/physics.h StateChangeOre). Both
		// keep the drop's temperature, and the latent heat of fusion goes to the gas.
		private static void Freeze(CellState s, int index, Vector2 position, Element drop,
			Element frozen, double m, double td, byte diseaseIdx, int diseaseCount)
		{
			Element ore = drop.lowTempTransitionOreID != SimHashes.Vacuum
				? ElementLoader.FindElementByHash(drop.lowTempTransitionOreID)
				: null;
			double oreShare = ore != null ? Mathf.Clamp01(drop.lowTempTransitionOreMassConversion) : 0.0;
			double oreKg = m * oreShare;
			double mainKg = m - oreKg;
			int oreGerms = oreShare > 0.0 ? (int)(diseaseCount * oreShare) : 0;
			int mainGerms = diseaseCount - oreGerms;
			float t = (float)td;
			Vector3 at = new Vector3(position.x, position.y, Grid.GetLayerZ(Grid.SceneLayer.Ore));

			if (mainKg > 0.0 && frozen.substance != null)
			{
				frozen.substance.SpawnResource(at, (float)mainKg, t, diseaseIdx, mainGerms);
				PhaseJumpKJ += mainKg * (frozen.specificHeatCapacity - drop.specificHeatCapacity) * td;
			}
			if (oreKg > 0.0 && ore != null && ore.substance != null)
			{
				ore.substance.SpawnResource(at, (float)oreKg, t, diseaseIdx, oreGerms);
				PhaseJumpKJ += oreKg * (ore.specificHeatCapacity - drop.specificHeatCapacity) * td;
			}
			if (MaterialPropertyRegistry.TryGetLatentHeatOfFusionJPerKg(drop.id, out float fusionJ)
				&& fusionJ > 0f)
			{
				double released = m * fusionJ / 1000.0;
				s.PendingKJ += released;
				LatentKJ += released;
			}
			FrozenInFlightKg += m;
			removals.Add(index);
		}

		// ------------------------------------------------------------------ cells

		private sealed class CellState
		{
			public int Cell;
			public int Frame;
			public double GasC;
			public double GridT;
			public float PressurePa;
			public double PendingKJ;
			// What the last postfix sent, and the one before it. GridLive: Touch read GridT from the
			// live mixture (SIM_GasTemperature), not the published vanilla grid.
			public double SentKJ;
			public double SentPrevKJ;
			public bool GridLive;
			public Element Vapour;
			public double VapourKg;
			public double VapourKgT;
			public double SentVapourKg;
			public double SentPrevVapourKg;

			public double UnlandedKJ => SentKJ + (GridLive ? 0.0 : SentPrevKJ);
			public double UnlandedVapourKg => SentVapourKg + (GridLive ? 0.0 : SentPrevVapourKg);
			public double EffectiveTemperature => GridT + (PendingKJ + UnlandedKJ) / GasC;
		}

		private static readonly Dictionary<int, CellState> cells = new Dictionary<int, CellState>();
		private static readonly Stack<CellState> pool = new Stack<CellState>();
		private static readonly ushort[] species = new ushort[GasMixtureFacade.MaxSpeciesPerCell];
		private static readonly float[] speciesKg = new float[GasMixtureFacade.MaxSpeciesPerCell];

		// The cell's gas, read once a frame: the vanilla gas plus every mixture slot. Null when the
		// cell holds no gas to trade with: a liquid or solid cell, empty vacuum, or -- on an older
		// SimDLL -- a Vacuum-reading cell whose gas is all in the mixture layer, which Klei's
		// ModifyEnergy would refuse (the heat deleted).
		private static CellState Touch(int cell)
		{
			cells.TryGetValue(cell, out CellState s);
			if (s != null && s.Frame == frameStamp)
			{
				return s.GasC > 0.0 ? s : null;
			}
			Element gas = Grid.Element[cell];
			double c = 0.0;
			bool vanillaGas = gas != null && gas.IsGas && Grid.Mass[cell] > 0f;
			// A cell whose gas sits only in the mixture layer can read Vacuum -- or, in a room promoted
			// by SIM_PromoteRoomWithGas (Combustion's entrainment), its old gas element at zero mass
			// with a stale temperature (Methane, 0 kg, 3296 K, in one test). Both are
			// priced the way Combustion.GasHeatCapacity prices any cell without vanilla gas: heat
			// capacity from ReadComposition, temperature from TryGetTemperature, the cell skipped if
			// that read fails. Before this only Vacuum was read, and from the spark on every spray
			// particle met a zero-mass gas cell and the exchange did nothing.
			bool vacuum = gas != null && (gas.IsVacuum || gas.IsGas);
			double gridT = Grid.Temperature[cell];
			bool live = false;
			if (vanillaGas || vacuum)
			{
				c = vanillaGas ? Grid.Mass[cell] * (double)gas.specificHeatCapacity : 0.0;
				int n = GasMixtureFacade.ReadComposition(cell, species, speciesKg);
				for (int i = 0; i < n; i++)
				{
					if (speciesKg[i] > 0f && species[i] < ElementLoader.elements.Count)
					{
						c += speciesKg[i] * (double)ElementLoader.elements[species[i]].specificHeatCapacity;
					}
				}
				if (!vanillaGas && c > 0.0)
				{
					// The mixture's own temperature: the grid's is not it for a cell holding no vanilla
					// gas, and the request's direction and cap are taken from it.
					if (GasMixtureFacade.ModifyCellEnergyAvailable
						&& GasMixtureFacade.TryGetTemperature(cell, out float mixK) && mixK > 0f)
					{
						MixtureTouches++;
						gridT = mixK;
						live = true;
					}
					else
					{
						MixtureSkippedTouches++;
						c = 0.0;
					}
				}
			}
			if (s == null)
			{
				if (!(c > 0.0))
				{
					return null;
				}
				s = pool.Count > 0 ? pool.Pop() : new CellState();
				s.Cell = cell;
				s.PendingKJ = 0.0;
				s.SentKJ = 0.0;
				s.SentPrevKJ = 0.0;
				s.Vapour = null;
				s.VapourKg = 0.0;
				s.VapourKgT = 0.0;
				s.SentVapourKg = 0.0;
				s.SentPrevVapourKg = 0.0;
				cells[cell] = s;
			}
			s.Frame = frameStamp;
			s.GasC = c;
			s.GridT = gridT;
			s.GridLive = live;
			s.PressurePa = c > 0.0 ? PipeNetworkFacade.AmbientPressurePa(cell) : 0f;
			return c > 0.0 ? s : null;
		}

		private static void AddVapour(CellState s, Element vapour, double kg, double temperatureK)
		{
			if (s.Vapour != null && s.Vapour != vapour && s.VapourKg > 0.0)
			{
				SendVapour(s);
			}
			s.Vapour = vapour;
			s.VapourKg += kg;
			s.VapourKgT += kg * temperatureK;
		}

		private static void SendVapour(CellState s)
		{
			if (s.Vapour == null || !(s.VapourKg > 0.0))
			{
				return;
			}
			float t = (float)(s.VapourKgT / s.VapourKg);
			SimMessages.AddRemoveSubstance(s.Cell, s.Vapour.id, CellEventLogger.Instance.FallingWaterAddToSim,
				(float)s.VapourKg, t, byte.MaxValue, 0);
			VapourMessages++;
			s.SentVapourKg += s.VapourKg;
			s.VapourKg = 0.0;
			s.VapourKgT = 0.0;
		}

		// ------------------------------------------------------------------ per sim tick

		private static readonly List<int> retire = new List<int>();

		private static void SimTickPostfix()
		{
			if (!available || cells.Count == 0)
			{
				return;
			}
			retire.Clear();
			foreach (CellState s in cells.Values)
			{
				// Where a send shows up depends on which reading GridT came from. The sim is pipelined:
				// a message sent in this postfix is queued into the frame the next Game.UnsafeSim200ms
				// kicks onto the sim's worker (NewGameFrame, then PrepareGameData), and that
				// PrepareGameData publishes the frame the worker finished BEFORE it (simdll.cpp, the
				// Pending/queue comment). So the published grid -- Grid.Temperature and Grid.Mass --
				// shows a send two calls later. The mixture reads (SIM_GasTemperature,
				// ReadComposition) WaitIdle for the worker and read the live world, which shows it one
				// call later. Touch runs in World.LateUpdate, after this postfix, so at the next
				// postfix a GridT read live lacks the last postfix's send, and one read from the grid
				// lacks the last two. Measured under a one-tick rule in a sprinkler
				// test: mixture-only cells landed 0.96 at +1 tick, cells with vanilla
				// gas 0.00 at +1 and 1.00 at +2. Each tick's send is kept in its own bucket; one sum
				// whose tick a new send overwrote kept a landed debit.
				double unlandedKJ = s.UnlandedKJ;
				s.SentPrevKJ = s.SentKJ;
				s.SentPrevVapourKg = s.SentVapourKg;
				s.SentKJ = 0.0;
				s.SentVapourKg = 0.0;
				bool sent = false;
				if (s.PendingKJ != 0.0)
				{
					float kj = (float)s.PendingKJ;
					double after = s.GridT + (s.PendingKJ + unlandedKJ) / s.GasC;
					if (after <= 0.0 || after >= global::Sim.MaxTemperature)
					{
						ClampedKJ += Math.Abs(s.PendingKJ);
					}
					// Priced against both layers where the SimDLL can (see MIXTURE GAS above); a
					// vanilla gas cell with no slots gets Klei's arithmetic either way.
					if (!GasMixtureFacade.ModifyCellEnergy(s.Cell, kj))
					{
						SimMessages.ModifyEnergy(s.Cell, kj, global::Sim.MaxTemperature,
							SimMessages.EnergySourceID.StructureTemperature);
					}
					EnergyMessages++;
					s.SentKJ += s.PendingKJ;
					s.PendingKJ = 0.0;
					sent = true;
				}
				if (s.VapourKg > 0.0)
				{
					SendVapour(s);
					sent = true;
				}
				if (!sent && s.SentPrevKJ == 0.0 && s.SentPrevVapourKg == 0.0 && s.Frame != frameStamp)
				{
					retire.Add(s.Cell);
				}
			}
			for (int i = 0; i < retire.Count; i++)
			{
				if (cells.TryGetValue(retire[i], out CellState s))
				{
					cells.Remove(retire[i]);
					pool.Push(s);
				}
			}
		}
	}
}
