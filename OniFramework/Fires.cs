using System;
using System.Collections.Generic;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// One burning cell, as <see cref="Fires"/> reads it at the moment of the query.
	/// </summary>
	public struct FireState
	{
		/// <summary>The cell the burns happen at (<see cref="Combustion.BurnAt"/>'s cell).</summary>
		public int Cell;

		/// <summary>Fuel burned here, kg/s, averaged over <see cref="Fires.TimeConstantSeconds"/> and
		/// decayed to now.</summary>
		public float RateKgPerS;

		/// <summary>How big the fire is, 0..1: <see cref="RateKgPerS"/> over
		/// <see cref="Fires.FullFlameKgPerS"/>, plus <see cref="TemperatureTerm"/>, clamped. The
		/// shape of Stationeers' <c>AtmosphericFire.GetFlameParticleData</c> size.</summary>
		public float Intensity;

		/// <summary>The recent burns' <see cref="BurnResult.CleanBurn"/>, weighted by fuel: 1 burns
		/// clean, lower is sootier.</summary>
		public float CleanBurn;

		/// <summary>The recent burns' product temperature, K, weighted by fuel.</summary>
		public float TemperatureK;

		/// <summary>Stationeers' temperature term: (T - 293.15) / (5000 - 293.15), clamped to
		/// 0..0.5. What a flame's colour is indexed by.</summary>
		public float TemperatureTerm;

		/// <summary>The latest burn here was a GAS -- fuel burning in the air, not a
		/// solid or liquid on the floor. A visual draws it as a body of flame filling the cell rather
		/// than a flame standing on its base.</summary>
		public bool InAir;
	}

	/// <summary>
	/// WHERE THE FIRES ARE -- the continuous view of <see cref="Combustion.BurnAt"/>'s discrete
	/// burns, for anything that draws, lights or sounds a fire. (The smoke system came from an idea
	/// by Kaz.)
	///
	/// A burn is one call; a fire is something that is there between calls and dies down after the
	/// last one. Each completed burn adds its fuel to an exponential average of the burn rate at its
	/// cell, time constant <see cref="TimeConstantSeconds"/>, so a steady fire reads its real kg/s and
	/// a fire that stops fades over a few seconds instead of blinking out. The average is decayed
	/// LAZILY, at the moment of a read, so there is no per-frame cost with or without fires. Clean
	/// burn and temperature are averaged the same way, weighted by fuel.
	///
	/// Time is GAME time (<c>GameClock</c>): a paused game holds its fires exactly as they are.
	///
	/// NOT SIMULATION. Nothing here is read by the sim, saved, or draws from any random stream, so
	/// the determinism and multiplayer work is not touched by it. A loaded world starts with no fires
	/// and they come back with the next burns.
	///
	/// Fed by <see cref="Combustion"/> itself (no subscription needed); <see cref="Combustion.Install"/>
	/// is what arms it. Game thread only.
	/// </summary>
	public static class Fires
	{
		/// <summary>Seconds of game time the burn rate is averaged over, and roughly how long a
		/// fire takes to die down after its last burn. Default 1.5.</summary>
		public static float TimeConstantSeconds = 1.5f;

		/// <summary>The burn rate that makes a full-size fire, kg/s. Default 0.025: vanilla's
		/// Campfire burns its wood at exactly this (<c>CampfireConfig</c>, 0.025 kg/s), so a
		/// campfire-sized burn draws a campfire-sized flame.</summary>
		public static float FullFlameKgPerS = 0.025f;

		/// <summary>Below this <see cref="FireState.Intensity"/> a fire is gone and is dropped.
		/// The role of Stationeers' <c>AtmosphericFire.MinCombustionForFlameFX</c>; the value is
		/// ours.</summary>
		public static float MinIntensity = 0.005f;

		private const float TemperatureTermFloorK = 293.15f;
		private const float TemperatureTermCeilingK = 5000f;

		private sealed class Entry
		{
			public float Rate;
			public float LastTime;
			public float Clean;
			public float TemperatureK;
			public bool InAir;
		}

		private static readonly Dictionary<int, Entry> entries = new Dictionary<int, Entry>();
		private static readonly List<int> scratch = new List<int>();
		private static Game owner;

		/// <summary>Fires currently tracked (some may have decayed below
		/// <see cref="MinIntensity"/> since the last prune).</summary>
		public static int Count
		{
			get
			{
				CheckOwner();
				return entries.Count;
			}
		}

		/// <summary>The fire at <paramref name="cell"/> as of now, if there is one.</summary>
		public static bool TryGet(int cell, out FireState state)
		{
			CheckOwner();
			Entry e;
			if (!entries.TryGetValue(cell, out e))
			{
				state = default(FireState);
				return false;
			}
			state = Read(cell, e, Now());
			return state.Intensity >= MinIntensity;
		}

		/// <summary>
		/// Every fire as of now, appended to <paramref name="into"/> (which is not cleared, so a
		/// caller can reuse one list per frame). Fires below <see cref="MinIntensity"/> are left out.
		/// </summary>
		public static void GetActive(List<FireState> into)
		{
			CheckOwner();
			if (entries.Count == 0)
			{
				return;
			}
			float now = Now();
			foreach (KeyValuePair<int, Entry> kv in entries)
			{
				FireState s = Read(kv.Key, kv.Value, now);
				if (s.Intensity >= MinIntensity)
				{
					into.Add(s);
				}
			}
		}

		/// <summary>Stationeers' temperature term for a temperature, 0..0.5.</summary>
		public static float TemperatureTermOf(float temperatureK)
		{
			if (!(temperatureK > TemperatureTermFloorK))
			{
				return 0f;
			}
			return Mathf.Clamp((temperatureK - TemperatureTermFloorK)
				/ (TemperatureTermCeilingK - TemperatureTermFloorK), 0f, 0.5f);
		}

		/// <summary>Forget every fire. A rig starting its window, or a mod that wants a clean
		/// slate.</summary>
		public static void Clear()
		{
			entries.Clear();
		}

		// Called by Combustion.Complete for every burn, lit or not.
		internal static void OnBurn(int cell, BurnResult r, bool inAir)
		{
			if (r.Extinguished || !(r.FuelKg > 0f))
			{
				return;
			}
			CheckOwner();
			float now = Now();
			float tau = Tau();
			Entry e;
			if (!entries.TryGetValue(cell, out e))
			{
				e = new Entry { Clean = r.CleanBurn, TemperatureK = r.ProductTemperatureK };
				entries[cell] = e;
			}
			else
			{
				e.Rate *= Decay(now - e.LastTime, tau);
			}
			// rate * tau is the fuel mass the average currently "holds"; the new burn's weight
			// against it is its share of the total.
			float held = e.Rate * tau;
			float weight = r.FuelKg / (held + r.FuelKg);
			e.Clean += (r.CleanBurn - e.Clean) * weight;
			if (r.ProductTemperatureK > 0f)
			{
				e.TemperatureK += (r.ProductTemperatureK - e.TemperatureK) * weight;
			}
			e.Rate += r.FuelKg / tau;
			e.LastTime = now;
			e.InAir = inAir;
		}

		// Called from Combustion's per-tick bind: drop the fires that have died down.
		internal static void Prune()
		{
			if (entries.Count == 0)
			{
				return;
			}
			CheckOwner();
			float now = Now();
			scratch.Clear();
			foreach (KeyValuePair<int, Entry> kv in entries)
			{
				if (Read(kv.Key, kv.Value, now).Intensity < MinIntensity)
				{
					scratch.Add(kv.Key);
				}
			}
			for (int i = 0; i < scratch.Count; i++)
			{
				entries.Remove(scratch[i]);
			}
		}

		private static FireState Read(int cell, Entry e, float now)
		{
			float rate = e.Rate * Decay(now - e.LastTime, Tau());
			float term = TemperatureTermOf(e.TemperatureK);
			float full = FullFlameKgPerS > 0f ? FullFlameKgPerS : 0.025f;
			// Stationeers: size = clamp(FuelBurnedRatio * 100 + t, 0.01, 1). The temperature term
			// only adds to a fire that is burning, so a hot ember of a dead fire is not a flame.
			float intensity = rate > 0f ? Mathf.Clamp(rate / full + term * Mathf.Min(1f, rate / full),
				0f, 1f) : 0f;
			return new FireState
			{
				Cell = cell,
				RateKgPerS = rate,
				Intensity = intensity,
				CleanBurn = e.Clean,
				TemperatureK = e.TemperatureK,
				TemperatureTerm = term,
				InAir = e.InAir,
			};
		}

		private static float Decay(float dt, float tau)
		{
			return dt > 0f ? Mathf.Exp(-dt / tau) : 1f;
		}

		private static float Tau()
		{
			return TimeConstantSeconds > 0.01f ? TimeConstantSeconds : 0.01f;
		}

		private static float Now()
		{
			return GameClock.Instance != null ? GameClock.Instance.GetTime() : 0f;
		}

		// A new Game is a new world: no fire crosses into it.
		private static void CheckOwner()
		{
			if (!ReferenceEquals(owner, Game.Instance))
			{
				entries.Clear();
				owner = Game.Instance;
			}
		}
	}
}
