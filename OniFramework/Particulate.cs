using System;

namespace OniFramework
{
	/// <summary>
	/// The four lanes of <see cref="Particulate"/>. The numbers are the sim's lane indices
	/// (<c>ext::ParticulateLane</c>), shared by the airborne property and the deposit it settles
	/// into, and are part of the save format: a lane never changes number.
	/// </summary>
	public enum ParticulateLane
	{
		/// <summary>Carbon from an incomplete burn: fine, lingers longest.</summary>
		Soot = 0,

		/// <summary>The mineral residue of a burn.</summary>
		Ash = 1,

		/// <summary>Mechanical: digging, crushing, wind. Coarse, falls fastest.</summary>
		Dust = 2,

		/// <summary>Reserved for a mod's own particulate. The sim gives it no settling rate, so
		/// it stays in the air until a rate is set or its gas leaves the cell.</summary>
		Spare = 3,
	}

	/// <summary>
	/// PARTICULATE IN THE AIR, AND WHAT IT LEAVES BEHIND. (The smoke system came from an idea by
	/// Kaz.) Every gas cell carries four lanes of airborne particulate
	/// (<see cref="ParticulateLane"/>), in kg, in the first-party cell property
	/// <see cref="PropertyName"/>; every cell carries the same four lanes of settled DEPOSIT in
	/// <see cref="DepositPropertyName"/>. The sim does the rest:
	/// <list type="bullet">
	/// <item><b>it rides the air</b> -- every gas mover carries its share, so smoke goes where a
	/// draught takes it, and it evens out between neighbouring gas cells of any gas at
	/// <see cref="MixingShare"/>, never into water or rock;</item>
	/// <item><b>it settles</b>, each lane at its own half-life (<see cref="SetHalfLife"/>), into
	/// the same lane of the deposit on the same cell -- <see cref="SurfaceMultiplier"/> times
	/// faster in a cell that borders a solid one, so walls and floors blacken first;</item>
	/// <item><b>it is conserved</b>: a cell that stops holding gas -- pumped out, dug, condensed,
	/// filled -- drops its whole airborne amount into its deposit. Particulate is matter, unlike
	/// <see cref="Odour"/> (<see cref="CellPropertyTransport.FollowsGasMassConserved"/>).</item>
	/// </list>
	///
	/// <b>WHAT IT DOES NOT DO YET.</b> This is the carrier; emitters come from a gameplay mod or
	/// another surface (<see cref="Combustion"/> makes smoke). A pump or a duplicant breathing takes gas and leaves its
	/// particulate on the cell, where the next gas to arrive picks it up; carrying it into pipes
	/// and lungs is planned. The deposit is a number per cell, not drawn and not cleaned by
	/// anything; making it grime is planned. A promoted room (the volume-fraction gas model)
	/// carries and mixes particulate, but gas pooling inside such a room does not carry it.
	///
	/// Every rate here is QUEUED, lands next tick, and is NOT SAVED: set it once per session.
	/// The amounts themselves are saved with the world. Inert on a SimDLL without the properties.
	/// </summary>
	public static class Particulate
	{
		/// <summary><c>ext::kParticulateProperty</c>: F32 kg, one component per lane, carried by
		/// the cell's gas.</summary>
		public const string PropertyName = "sim.particulate";

		/// <summary><c>ext::kDepositProperty</c>: F32 kg, one component per lane, static on the
		/// cell.</summary>
		public const string DepositPropertyName = "sim.deposit";

		/// <summary><c>ext::kParticulateLanes</c>. Fixed: changing it is a MAJOR bump on both
		/// sides.</summary>
		public const int Lanes = 4;

		/// <summary>What the SimDLL gives each lane at registration, in game seconds of still open
		/// air. Placeholders ordered so the lanes feel different -- dust half a cycle, ash one,
		/// soot three -- and meant to be replaced by a gameplay mod's balance. The spare lane does
		/// not settle (0).</summary>
		public static float DefaultHalfLife(ParticulateLane lane)
		{
			switch (lane)
			{
				case ParticulateLane.Soot: return 1800f;
				case ParticulateLane.Ash: return 600f;
				case ParticulateLane.Dust: return 300f;
				default: return 0f;
			}
		}

		/// <summary><c>ext::kParticulateDefaultSurfaceMultiplier</c>.</summary>
		public const float DefaultSurfaceMultiplier = 4f;

		private static int propertyIdx = -1;
		private static int depositIdx = -1;
		private static readonly float[] halfLives =
		{
			DefaultHalfLife(ParticulateLane.Soot),
			DefaultHalfLife(ParticulateLane.Ash),
			DefaultHalfLife(ParticulateLane.Dust),
			DefaultHalfLife(ParticulateLane.Spare),
		};
		private static float surfaceMultiplier = DefaultSurfaceMultiplier;
		private static float mixingShare = SimExtCellProperties.DefaultMixingShare;

		/// <summary>The registered index of <see cref="PropertyName"/>, or -1 on a SimDLL that
		/// has none (stock, or an older custom one).</summary>
		public static int PropertyIndex
		{
			get
			{
				if (propertyIdx < 0)
				{
					propertyIdx = SimExtCellProperties.Find(PropertyName);
				}
				return propertyIdx;
			}
		}

		/// <summary>The registered index of <see cref="DepositPropertyName"/>, or -1.</summary>
		public static int DepositPropertyIndex
		{
			get
			{
				if (depositIdx < 0)
				{
					depositIdx = SimExtCellProperties.Find(DepositPropertyName);
				}
				return depositIdx;
			}
		}

		/// <summary>Whether this SimDLL carries particulate at all.</summary>
		public static bool Available
		{
			get { return PropertyIndex >= 0 && DepositPropertyIndex >= 0; }
		}

		/// <summary>
		/// The airborne <paramref name="lane"/> particulate in <paramref name="cell"/>, in kg; 0 on
		/// a SimDLL without the property. Takes the sim's worker barrier: fine for a hover card or
		/// a probe, wrong for a sweep -- publish the property and read it through
		/// <see cref="SimExtFrame"/>.
		/// </summary>
		public static float Read(int cell, ParticulateLane lane)
		{
			return ReadLane(PropertyIndex, cell, lane);
		}

		/// <summary>The settled <paramref name="lane"/> deposit on <paramref name="cell"/>, in kg.
		/// Same barrier as <see cref="Read"/>.</summary>
		public static float ReadDeposit(int cell, ParticulateLane lane)
		{
			return ReadLane(DepositPropertyIndex, cell, lane);
		}

		/// <summary>
		/// Every airborne lane of <paramref name="cell"/> into <paramref name="byLane"/>, which
		/// must hold <see cref="Lanes"/> values, indexed by <see cref="ParticulateLane"/>; returns
		/// the total kg. Same barrier as <see cref="Read"/>.
		/// </summary>
		public static float Composition(int cell, float[] byLane)
		{
			return Fill(PropertyIndex, cell, byLane);
		}

		/// <summary><see cref="Composition"/> for the deposit.</summary>
		public static float DepositComposition(int cell, float[] byLane)
		{
			return Fill(DepositPropertyIndex, cell, byLane);
		}

		/// <summary>
		/// Put <paramref name="kg"/> of <paramref name="lane"/> particulate into
		/// <paramref name="cell"/>'s air, or take some out with a negative amount. Returns false,
		/// sending nothing, on a SimDLL without the property or an invalid cell.
		///
		/// The SIM decides whether the cell carries gas, because a cell of a promoted room holds
		/// gas that <c>Grid.IsGas</c> cannot see. A cell holding no gas is refused whole on
		/// <c>sim.message_refused</c>, as is an amount that is not finite or would take the lane
		/// below zero. This adds matter the caller is accounting for: the sim does not take it
		/// from anywhere. Queued: it lands on the next tick.
		/// </summary>
		public static bool Emit(int cell, ParticulateLane lane, float kg)
		{
			if (PropertyIndex < 0 || !Grid.IsValidCell(cell))
			{
				return false;
			}
			SimExtCellProperties.AddFloat(PropertyIndex, cell, kg, (int)lane);
			return true;
		}

		/// <summary>
		/// Add <paramref name="kg"/> of <paramref name="lane"/> to <paramref name="cell"/>'s
		/// deposit, or remove some with a negative amount -- what a cleaning errand calls with what
		/// it scrubbed off. Any cell, solid included. Refused on <c>sim.message_refused</c> if it
		/// would take the lane below zero, so read first and remove at most what is there. Queued.
		/// </summary>
		public static bool AddDeposit(int cell, ParticulateLane lane, float kg)
		{
			if (DepositPropertyIndex < 0 || !Grid.IsValidCell(cell))
			{
				return false;
			}
			SimExtCellProperties.AddFloat(DepositPropertyIndex, cell, kg, (int)lane);
			return true;
		}

		/// <summary>The half-life last set for <paramref name="lane"/> through this class, or its
		/// default. The sim publishes no read-back for it.</summary>
		public static float HalfLife(ParticulateLane lane)
		{
			int l = (int)lane;
			return l >= 0 && l < Lanes ? halfLives[l] : 0f;
		}

		/// <summary>
		/// How long <paramref name="lane"/> stays airborne in still open air, in game seconds; 0
		/// or less and it never settles (it still drops out when its gas leaves the cell).
		/// Replaces the default until the game restarts.
		/// </summary>
		public static void SetHalfLife(ParticulateLane lane, float seconds)
		{
			int l = (int)lane;
			if (l < 0 || l >= Lanes || float.IsNaN(seconds) || float.IsInfinity(seconds))
			{
				return;
			}
			halfLives[l] = seconds > 0f ? seconds : 0f;
			Send(l, halfLives[l]);
		}

		/// <summary>
		/// How many times faster particulate settles in a cell that borders a solid one (left,
		/// right, above or below) -- the reason soot shows on walls and ceilings first. One number
		/// for all four lanes; below 1 it is 1.
		/// </summary>
		public static float SurfaceMultiplier
		{
			get { return surfaceMultiplier; }
			set
			{
				if (float.IsNaN(value) || float.IsInfinity(value))
				{
					return;
				}
				surfaceMultiplier = value > 1f ? value : 1f;
				// The multiplier rides on every settle message; one naming lane 0 carries it
				// without disturbing the other lanes' half-lives.
				Send(0, halfLives[0]);
			}
		}

		/// <summary>
		/// How fast particulate evens out between neighbouring gas cells: the fraction of a pair's
		/// gap per kilogram closed per substep. <see cref="SimExtCellProperties.DefaultMixingShare"/>
		/// unless set; 0 leaves it spreading only where the air itself moves. Clamped to 0..1 by
		/// the sim.
		/// </summary>
		public static float MixingShare
		{
			get { return mixingShare; }
			set
			{
				float clamped = value < 0f ? 0f : (value > 1f ? 1f : value);
				mixingShare = clamped;
				if (PropertyIndex >= 0)
				{
					SimExtCellProperties.SetMixing(PropertyIndex, clamped);
				}
			}
		}

		private static void Send(int lane, float halfLife)
		{
			if (PropertyIndex >= 0 && DepositPropertyIndex >= 0)
			{
				SimExtCellProperties.SetSettle(PropertyIndex, lane, halfLife, surfaceMultiplier,
					DepositPropertyIndex);
			}
		}

		private static float ReadLane(int idx, int cell, ParticulateLane lane)
		{
			float v;
			if (idx < 0 || !SimExtCellProperties.TryReadFloat(idx, cell, out v, (int)lane))
			{
				return 0f;
			}
			return v;
		}

		private static float Fill(int idx, int cell, float[] byLane)
		{
			if (byLane == null || byLane.Length < Lanes)
			{
				throw new ArgumentException("needs room for " + Lanes + " lanes", "byLane");
			}
			float total = 0f;
			for (int l = 0; l < Lanes; l++)
			{
				byLane[l] = ReadLane(idx, cell, (ParticulateLane)l);
				total += byLane[l];
			}
			return total;
		}
	}
}
