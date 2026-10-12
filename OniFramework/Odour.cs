using System;

namespace OniFramework
{
	/// <summary>
	/// The three odour channels of <see cref="Odour"/>. The numbers are the sim's lane indices
	/// (<c>ext::OdourLane</c>) and are part of the save format: a channel never changes number.
	/// </summary>
	public enum OdourChannel
	{
		/// <summary>Duplicants: sweat, grime, a body that has not seen a shower.</summary>
		Funk = 0,

		/// <summary>Polluted oxygen, slime -- the things a colony's air goes bad with.</summary>
		Stink = 1,

		/// <summary>Spoiled food, decaying matter, a corpse.</summary>
		Rot = 2,
	}

	/// <summary>
	/// ODOUR IN THE AIR.
	/// Every gas cell carries three channels of odour (<see cref="OdourChannel"/>) in the
	/// first-party cell property <see cref="PropertyName"/>, in an arbitrary unit -- whatever an
	/// emitter says it put there. The sim does the rest:
	/// <list type="bullet">
	/// <item><b>it rides the air</b> -- every gas mover carries its share, so a smell goes where
	/// a draught takes it (<see cref="CellPropertyTransport.FollowsGasMass"/>);</item>
	/// <item><b>it spreads</b> between neighbouring gas cells of any gas, at
	/// <see cref="MixingShare"/>, but never into water or rock;</item>
	/// <item><b>it fades</b>, each channel at its own half-life (<see cref="SetHalfLife"/>), and a
	/// channel below <see cref="Floor"/> reads exactly zero;</item>
	/// <item><b>it leaves with its gas</b>: a cell that stops holding gas -- pumped out, dug,
	/// condensed, filled with sand -- keeps none. Odour is not conserved and nothing reports
	/// it.</item>
	/// </list>
	///
	/// <b>WHAT IT DOES NOT DO.</b> Nothing reacts to it: the framework hands gameplay three
	/// numbers per cell, and whether a duplicant notices, and which channel wins, is a gameplay
	/// mod's call. A promoted room (the volume-fraction gas model) carries
	/// odour and mixes it, but gas pooling inside such a room does not carry it, so there it
	/// spreads by mixing alone.
	///
	/// Every rate here is QUEUED, lands next tick, and is NOT SAVED: set it once per session.
	/// The values themselves are saved with the world. Inert on a SimDLL without the property.
	/// </summary>
	public static class Odour
	{
		/// <summary><c>ext::kOdourProperty</c>: F32, arbitrary unit, one component per channel.</summary>
		public const string PropertyName = "sim.odour";

		/// <summary><c>ext::kOdourLanes</c>. Fixed: changing it is a MAJOR bump on both sides.</summary>
		public const int Channels = 3;

		/// <summary>What the SimDLL gives each channel at registration, in game seconds.
		/// Placeholders ordered so the channels feel different -- funk a fifth of a cycle, stink
		/// half, rot a whole one -- and meant to be replaced by a gameplay mod's balance.</summary>
		public static float DefaultHalfLife(OdourChannel channel)
		{
			switch (channel)
			{
				case OdourChannel.Funk: return 120f;
				case OdourChannel.Stink: return 300f;
				case OdourChannel.Rot: return 600f;
				default: return 0f;
			}
		}

		/// <summary><c>ext::kOdourDefaultFloor</c>.</summary>
		public const float DefaultFloor = 0.001f;

		private static int propertyIdx = -1;
		private static readonly float[] halfLives =
		{
			DefaultHalfLife(OdourChannel.Funk),
			DefaultHalfLife(OdourChannel.Stink),
			DefaultHalfLife(OdourChannel.Rot),
		};
		private static float floor = DefaultFloor;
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

		/// <summary>Whether this SimDLL carries odour at all.</summary>
		public static bool Available
		{
			get { return PropertyIndex >= 0; }
		}

		/// <summary>
		/// The <paramref name="channel"/> odour in <paramref name="cell"/>; 0 on a SimDLL without
		/// the property. Takes the sim's worker barrier: fine for a hover card or a probe, wrong
		/// for a sweep -- publish the property and read it through <see cref="SimExtFrame"/>.
		/// </summary>
		public static float Read(int cell, OdourChannel channel)
		{
			float v;
			if (PropertyIndex < 0 || !SimExtCellProperties.TryReadFloat(PropertyIndex, cell, out v, (int)channel))
			{
				return 0f;
			}
			return v;
		}

		/// <summary>
		/// Every channel of <paramref name="cell"/> into <paramref name="byChannel"/>, which must
		/// hold <see cref="Channels"/> values, indexed by <see cref="OdourChannel"/>; returns the
		/// sum. Same barrier as <see cref="Read"/>.
		/// </summary>
		public static float Composition(int cell, float[] byChannel)
		{
			if (byChannel == null || byChannel.Length < Channels)
			{
				throw new ArgumentException("needs room for " + Channels + " channels", "byChannel");
			}
			float total = 0f;
			for (int c = 0; c < Channels; c++)
			{
				byChannel[c] = Read(cell, (OdourChannel)c);
				total += byChannel[c];
			}
			return total;
		}

		/// <summary>
		/// Put <paramref name="amount"/> of <paramref name="channel"/> odour into
		/// <paramref name="cell"/>'s air, or take some out with a negative amount. Returns false,
		/// sending nothing, on a SimDLL without the property or an invalid cell.
		///
		/// The SIM decides whether the cell carries gas, not this method, because a cell of a
		/// promoted room holds gas that <c>Grid.IsGas</c> cannot see. A cell holding no gas --
		/// rock, water, vacuum -- is refused whole on <c>sim.message_refused</c>, as is an amount
		/// that is not finite or would take the channel below zero, so a caller that must know
		/// subscribes to that stream. Queued: it lands on the next tick.
		/// </summary>
		public static bool Emit(int cell, OdourChannel channel, float amount)
		{
			if (PropertyIndex < 0 || !Grid.IsValidCell(cell))
			{
				return false;
			}
			SimExtCellProperties.AddFloat(PropertyIndex, cell, amount, (int)channel);
			return true;
		}

		/// <summary>The half-life last set for <paramref name="channel"/> through this class, or
		/// its default. The sim publishes no read-back for it.</summary>
		public static float HalfLife(OdourChannel channel)
		{
			int c = (int)channel;
			return c >= 0 && c < Channels ? halfLives[c] : 0f;
		}

		/// <summary>
		/// How long <paramref name="channel"/> lingers in still air, in game seconds; 0 or less
		/// and it never fades. Replaces the default until the game restarts.
		/// </summary>
		public static void SetHalfLife(OdourChannel channel, float seconds)
		{
			int c = (int)channel;
			if (c < 0 || c >= Channels || float.IsNaN(seconds) || float.IsInfinity(seconds))
			{
				return;
			}
			halfLives[c] = seconds > 0f ? seconds : 0f;
			if (PropertyIndex >= 0)
			{
				SimExtCellProperties.SetDecay(PropertyIndex, c, halfLives[c], floor);
			}
		}

		/// <summary>
		/// The amount below which a decaying channel reads exactly zero -- one number for all
		/// three. This is also what bounds how far a faint smell spreads: mixing thins odour out,
		/// and the floor is where thin becomes none.
		/// </summary>
		public static float Floor
		{
			get { return floor; }
			set
			{
				if (float.IsNaN(value) || float.IsInfinity(value))
				{
					return;
				}
				floor = value > 0f ? value : 0f;
				if (PropertyIndex >= 0)
				{
					// The floor rides on every decay message; one naming channel 0 carries it
					// without disturbing the other two channels' half-lives.
					SimExtCellProperties.SetDecay(PropertyIndex, 0, halfLives[0], floor);
				}
			}
		}

		/// <summary>
		/// How fast odour evens out between neighbouring gas cells: the fraction of a pair's gap
		/// per kilogram closed per substep. <see cref="SimExtCellProperties.DefaultMixingShare"/>
		/// unless set; 0 leaves odour spreading only where the air itself moves. Clamped to 0..1
		/// by the sim.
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
	}
}
