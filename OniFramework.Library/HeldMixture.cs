namespace OniFramework
{
	/// <summary>
	/// A building that holds a gas MIXTURE in a real volume: a tank whose contents are several elements at one
	/// temperature and pressure, not the dominant-element view <see cref="ITankContentsSource"/> gives. A mixture tank
	/// building implements it, and Mod 5's IC10 MapAtmosphere looks
	/// for it with GetComponent before its Storage fallback, so a chip reads Pressure, TotalMoles and every Ratio on a
	/// reservoir as Stationeers' Tank logic does, without either mod referencing the other.
	/// </summary>
	public interface IHeldMixture
	{
		/// <summary>How many elements the mixture holds now; 0 when empty.</summary>
		int Count { get; }

		/// <summary>The ElementLoader index of entry <paramref name="i"/>, 0 &lt;= i &lt; <see cref="Count"/>.</summary>
		int ElementIdx(int i);

		/// <summary>The mass of entry <paramref name="i"/>, kg.</summary>
		float MassKg(int i);

		/// <summary>The mixture's one temperature, K.</summary>
		float TemperatureK { get; }

		/// <summary>The mixture's pressure in its volume, Pa; 0 when empty.</summary>
		float PressurePa { get; }

		/// <summary>The volume the mixture fills, m3. Always the tank's own, never 0.</summary>
		float VolumeM3 { get; }
	}
}
