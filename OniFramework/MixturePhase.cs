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
		}

		private const int CensusFields = 6;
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
			if (n < CensusFields)
			{
				return false;
			}
			census.CondensedKg = v[0];
			census.CondensedGasKJ = v[1];
			census.CondensedLiquidKJ = v[2];
			census.LatentKJ = v[3];
			census.RefusedKg = v[4];
			census.Drops = v[5];
			return true;
		}

		/// <summary>True when the loaded SimDLL publishes the census (0.52 or later).</summary>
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
