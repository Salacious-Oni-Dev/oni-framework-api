namespace OniFramework
{
	/// <summary>
	/// The arithmetic behind levelling a managed liquid run's TRAPPED store (headspace vapour) the way
	/// <see cref="GasMixtureFacade"/>'s LevelNetwork already levels its contents: every tile an equal
	/// share of the run's trapped mass, all at one temperature. Pure on purpose -- plain arrays in, plain
	/// arrays out, no game types -- so an offline test can prove its conservation.
	///
	/// WHY. A Stationeers pipe network owns ONE <c>Atmosphere</c> (<c>AtmosphericsNetwork._atmosphere</c>):
	/// its gas and liquid moles sit in one <c>GasMixture</c> at one temperature, so a network's vapour can
	/// never be uneven along it. ONI's conduits are per tile, and so is <see cref="PipeMatterFacade"/>'s
	/// trapped store. LevelNetwork levelled the contents but never the store, so vapour born uneven (a run
	/// that boiled before its first levelling) stayed uneven, and the native per-tile headspace condensation
	/// -- proportional to each tile's own trapped mass -- re-imprinted an alternating temperature on the
	/// levelled liquid every sim tick. Levelling
	/// the store too is the nearest per-tile equivalent of Stationeers' one body.
	///
	/// CONSERVATION. Sums are taken in double. Every tile gets <c>(float)(M / n)</c> except the last, which
	/// takes <c>(float)(M - (n - 1) * share)</c>, so the float shares add back to M within one rounding of
	/// the last tile. One species means one specific heat, so conserving sum(C*T) is conserving sum(m*T):
	/// the common temperature is <c>(float)(sum(m*T) / M)</c>, and the only residual is that float rounding.
	/// </summary>
	internal static class TrappedLevelling
	{
		internal enum Outcome
		{
			/// <summary>No tile holds anything.</summary>
			Nothing,
			/// <summary>Targets written to the output arrays.</summary>
			Levelled,
			/// <summary>More than one species in the run's store: left alone.</summary>
			SkippedMixed,
			/// <summary>The one species is not a gas (standing liquid or solid): left alone.</summary>
			SkippedNotGas,
			/// <summary>An even share would be under the floor: left alone rather than dusting every tile.</summary>
			SkippedNegligible,
		}

		/// <summary>
		/// Decides the run's levelled store. <paramref name="elementIdx"/>[i] is -1 for a tile that holds
		/// nothing. On <see cref="Outcome.Levelled"/>, <paramref name="shareKg"/>[0..count) holds each tile's
		/// new mass, all at <paramref name="levelK"/>, of <paramref name="species"/>. The before-sums are
		/// returned whatever the outcome, for the caller's conservation check.
		/// </summary>
		internal static Outcome Compute(int[] elementIdx, float[] massKg, float[] temperatureK, int count,
			System.Func<int, bool> isGas, float minShareKg, float[] shareKg,
			out int species, out float levelK, out double massBeforeKg, out double massTempBefore)
		{
			species = -1;
			levelK = 0f;
			massBeforeKg = 0.0;
			massTempBefore = 0.0;
			bool mixed = false;
			for (int i = 0; i < count; i++)
			{
				if (elementIdx[i] < 0 || !(massKg[i] > 0f))
				{
					continue;
				}
				if (species < 0)
				{
					species = elementIdx[i];
				}
				else if (elementIdx[i] != species)
				{
					mixed = true;
				}
				massBeforeKg += massKg[i];
				massTempBefore += (double)massKg[i] * temperatureK[i];
			}
			if (species < 0)
			{
				return Outcome.Nothing;
			}
			if (mixed)
			{
				return Outcome.SkippedMixed;
			}
			if (!isGas(species))
			{
				return Outcome.SkippedNotGas;
			}
			float share = (float)(massBeforeKg / count);
			if (!(share >= minShareKg))
			{
				return Outcome.SkippedNegligible;
			}
			levelK = (float)(massTempBefore / massBeforeKg);
			for (int i = 0; i < count - 1; i++)
			{
				shareKg[i] = share;
			}
			shareKg[count - 1] = (float)(massBeforeKg - (double)share * (count - 1));
			return Outcome.Levelled;
		}
	}
}
