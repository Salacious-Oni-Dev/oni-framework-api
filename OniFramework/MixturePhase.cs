using System;
using System.Runtime.InteropServices;

namespace OniFramework
{
	/// <summary>
	/// GAS IN A PROMOTED ROOM CONDENSES: the managed half of the mixture condensation pass.
	///
	/// <b>WHAT THE SIM DOES.</b> A promoted room keeps its gas in the mixture layer, which the
	/// vanilla state-change pass cannot see, so without this pass steam in a sealed room stayed steam at
	/// any temperature. Now a species whose PARTIAL pressure is over its saturation pressure (its
	/// registered curve, <c>P = A T^B</c>; the dew point is per species) condenses
	/// Stationeers' share of its excess each substep, capped so it never goes below saturation,
	/// into a falling-liquid record the game lands as ordinary liquid. The latent heat goes into the
	/// cell's shared temperature. A species with no registered curve uses Klei's fixed threshold.
	/// The drop passes Klei's own hand-off gates (the game must see the cell, the floor must take
	/// liquid, the sim must not be headless); a refused drop stays gas and is counted.
	///
	/// <b>THIN FILM.</b> A liquid film under the thin-liquid limit in a promoted cell
	/// becomes its vapour in that cell's mixture, up to saturation and the heat the cell holds
	/// above the evaporation temperature. The census carries its books.
	///
	/// <b>WHAT IS HERE.</b> The sim's books for it (<see cref="TryReadCensus"/>). The humidity
	/// reading is <see cref="GasMixtureFacade.TryGetRelativeHumidity"/>, and the two tunables
	/// (<c>MixtureCondensation</c>, <c>MixtureDropMinKg</c>) go through the tunables table like
	/// every other sim number.
	/// </summary>
	public static class MixturePhase
	{
		/// <summary>
		/// The sim's mixture-condensation census (<c>SIM_DebugMixturePhaseCensus</c>), cumulative
		/// since the sim was initialised: a reader takes deltas.
		/// </summary>
		public struct Census
		{
			/// <summary>Species mass taken out of the mixture and handed to the game as falling liquid, kg.</summary>
			public double CondensedKg;
			/// <summary>That mass's m c T as gas, at the temperature it left, kJ.</summary>
			public double CondensedGasKJ;
			/// <summary>The falling records' m c T as liquid, at the temperature the game lands them, kJ.</summary>
			public double CondensedLiquidKJ;
			/// <summary>Latent heat released into the cells' temperature (or into the drop, when the cell was left empty), kJ.</summary>
			public double LatentKJ;
			/// <summary>Mass that would have condensed but a hand-off gate refused; it stayed gas, kg.</summary>
			public double RefusedKg;
			/// <summary>Falling records pushed.</summary>
			public double Drops;
			/// <summary>
			/// Thin liquid film turned into its vapour in its own mixture cell instead of being
			/// deleted by the thin-liquid clear, kg (0 on an older sim).
			/// </summary>
			public double EvaporatedKg;
			/// <summary>That film's m c T as liquid, at the cell temperature it left, kJ.</summary>
			public double EvaporatedLiquidKJ;
			/// <summary>The vapour's m c T as gas, at the same temperature, kJ.</summary>
			public double EvaporatedGasKJ;
			/// <summary>Latent heat the cells paid out of their shared temperature for it, kJ.</summary>
			public double EvaporationLatentKJ;
			/// <summary>
			/// Thin film the clear deleted because the cell held no mixture gas, kg (every
			/// vanilla cell's film is here). This and the eight fields after it name the gate that
			/// stopped the evaporation, in the order the sim meets them; with
			/// <see cref="EvaporatedKg"/> they sum to the film the thin-liquid clear took. 0 on an
			/// older sim.
			/// </summary>
			public double FilmNoSlotsKg;
			/// <summary>Film deleted because the pass ran without a room graph, kg.</summary>
			public double FilmNoRoomsKg;
			/// <summary>Film deleted in a cell with mixture gas that is not mixture-owned, kg.</summary>
			public double FilmNotOwnedKg;
			/// <summary>Film deleted because its liquid has no vapour, closed family or registered curve, kg.</summary>
			public double FilmNoFamilyKg;
			/// <summary>Film deleted because the cell's eight slots hold other species, kg.</summary>
			public double FilmSlotsFullKg;
			/// <summary>Film deleted because the cell was not above its vapour's saturation temperature, kg.</summary>
			public double FilmAtOrBelowSatKg;
			/// <summary>Film deleted because the cell was at its saturation pressure, kg.</summary>
			public double FilmSaturatedKg;
			/// <summary>Film deleted because the cell's heat above saturation afforded none of it, kg.</summary>
			public double FilmNoHeatKg;
			/// <summary>Film left over, and deleted, after a partial evaporation, kg.</summary>
			public double FilmRemainderKg;
		}

		// The first six fields are the base census, then four evaporation fields and nine film gates. The sim copies as
		// many as the buffer holds and returns how many it has, so an older sim fills what it has and
		// leaves the rest 0.
		private const int CensusFieldsBase = 6;
		private const int CensusFieldsEvaporation = 10;
		private const int CensusFields = 19;
		private static bool censusUnavailable;

		/// <summary>
		/// Reads the <see cref="Census"/>. False on an older SimDLL or with no sim; latched
		/// after a missing export so a poller does not throw repeatedly. Takes the sim's barrier.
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
					n = SIM_DebugMixturePhaseCensus(p, v.Length);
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
			if (n < CensusFieldsBase)
			{
				return false;
			}
			census.CondensedKg = v[0];
			census.CondensedGasKJ = v[1];
			census.CondensedLiquidKJ = v[2];
			census.LatentKJ = v[3];
			census.RefusedKg = v[4];
			census.Drops = v[5];
			if (n >= CensusFieldsEvaporation)
			{
				census.EvaporatedKg = v[6];
				census.EvaporatedLiquidKJ = v[7];
				census.EvaporatedGasKJ = v[8];
				census.EvaporationLatentKJ = v[9];
			}
			if (n >= CensusFields)
			{
				census.FilmNoSlotsKg = v[10];
				census.FilmNoRoomsKg = v[11];
				census.FilmNotOwnedKg = v[12];
				census.FilmNoFamilyKg = v[13];
				census.FilmSlotsFullKg = v[14];
				census.FilmAtOrBelowSatKg = v[15];
				census.FilmSaturatedKg = v[16];
				census.FilmNoHeatKg = v[17];
				census.FilmRemainderKg = v[18];
			}
			return true;
		}

		/// <summary>True when the loaded SimDLL publishes the census.</summary>
		public static bool Available
		{
			get
			{
				return TryReadCensus(out _);
			}
		}

		[DllImport("SimDLL")]
		private static extern unsafe int SIM_DebugMixturePhaseCensus(double* buffer, int capacity);
	}
}
