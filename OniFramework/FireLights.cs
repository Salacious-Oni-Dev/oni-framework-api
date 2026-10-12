using System.Collections.Generic;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// THE ONE PLACE A FIRE'S COLOUR IS DECIDED, so its flame, its sparks and the light it casts
	/// agree. (The smoke system came from an idea by Kaz.)
	///
	/// Hue comes from TEMPERATURE, as Stationeers' open fire does (<c>AtmosphericFire</c> evaluates
	/// <c>AtmosphericsManager.TemperatureGradient</c> at the temperature term,
	/// <see cref="FireState.TemperatureTerm"/>): deep orange at room temperature through yellow to a
	/// blue-white at the term's 0.5 ceiling. Stationeers' gradient is an asset, not code, so the stops
	/// below are ours. SOOTINESS then darkens and reddens it by <c>1 - CleanBurn</c> times
	/// <see cref="SootTint"/> -- Stationeers uses clean burn only for its furnace window;
	/// using it on an open fire is our choice.
	/// </summary>
	public static class FireLook
	{
		/// <summary>How far a fully starved burn (clean burn 0) pulls the colour toward
		/// <see cref="SootColor"/>, 0..1. Default 0.6.</summary>
		public static float SootTint = 0.6f;

		/// <summary>The colour a sooty fire is pulled toward: a dull smoky red.</summary>
		public static Color SootColor = new Color(0.45f, 0.08f, 0.02f, 1f);

		/// <summary>Gradient stops: deep orange, orange, amber, yellow-white.</summary>
		public static Color[] Stops =
		{
			new Color(1.00f, 0.35f, 0.05f, 1f),
			new Color(1.00f, 0.50f, 0.10f, 1f),
			new Color(1.00f, 0.66f, 0.22f, 1f),
			new Color(1.00f, 0.85f, 0.55f, 1f),
		};

		/// <summary>The temperature term that reaches the END of the gradient. Default 1.0.
		///
		/// WHY THIS IS NOT 0.5. <see cref="Fires.TemperatureTermOf"/> clamps its term AT 0.5, which
		/// it reaches at about 2,650 K, and this ramp used to span exactly 0..0.5 -- so every fire
		/// at or above that temperature landed on the last stop, and the last stop was blue-white.
		/// Ordinary burns sit well above it, so ordinary fire rendered white instead of orange. Spanning 0..1 against a term that stops
		/// at 0.5 means the hottest fire in the game reaches the MIDDLE of the ramp, so a fire is
		/// orange, a hot one is amber, and nothing is ever white.</summary>
		public static float ColorTermSpan = 1.0f;

		/// <summary>The flame colour of a fire, alpha 1.</summary>
		public static Color FlameColor(FireState fire)
		{
			return FlameColor(fire.TemperatureTerm, fire.CleanBurn);
		}

		/// <summary>The flame colour for a temperature term (0..0.5) and a clean burn (0..1).</summary>
		public static Color FlameColor(float temperatureTerm, float cleanBurn)
		{
			Color[] stops = Stops;
			Color c;
			if (stops == null || stops.Length == 0)
			{
				c = new Color(1f, 0.6f, 0.15f, 1f);
			}
			else if (stops.Length == 1)
			{
				c = stops[0];
			}
			else
			{
				float span = ColorTermSpan > 0.01f ? ColorTermSpan : 0.01f;
				float x = Mathf.Clamp01(temperatureTerm / span) * (stops.Length - 1);
				int i = Mathf.Min((int)x, stops.Length - 2);
				c = Color.Lerp(stops[i], stops[i + 1], x - i);
			}
			float soot = Mathf.Clamp01(1f - cleanBurn) * Mathf.Clamp01(SootTint);
			c = Color.Lerp(c, SootColor, soot);
			c.a = 1f;
			return c;
		}
	}

	/// <summary>
	/// A LIGHT PER FIRE: vanilla's own <c>Light2D</c>, pooled, so a fire
	/// lights the room it is in the way vanilla's Campfire does (<c>CampfireConfig</c>: range 6, 450
	/// lux, a warm colour). Stationeers' open fire casts no light; this follows ONI instead, by
	/// choice.
	///
	/// Opt-in: nothing happens until <see cref="Enable"/>. Updated once per sim tick (the
	/// <see cref="SimExtFrame.Bound"/> cadence, 5 Hz), never per frame, and a light is only refreshed
	/// when its brightness, reach or colour has changed enough to see, because every refresh
	/// recomputes that light's patch of vanilla's light grid. At most <see cref="MaxLights"/> fires
	/// are lit, the biggest first.
	///
	/// Not saved: the lights are rebuilt from <see cref="Fires"/>, which a load empties.
	/// </summary>
	public static class FireLights
	{
		/// <summary>Lux at a full-size fire (<see cref="FireState.Intensity"/> 1). Default 450,
		/// vanilla's Campfire.</summary>
		public static int LuxAtFullFlame = 450;

		/// <summary>Range, cells, at a full-size fire. Default 6, vanilla's Campfire.</summary>
		public static float RangeAtFullFlame = 6f;

		/// <summary>Range, cells, at the smallest fire still lit. Default 2.</summary>
		public static float RangeAtSmallestFlame = 2f;

		/// <summary>Most lights at once. Default 64.</summary>
		public static int MaxLights = 64;

		private struct Shown
		{
			public int Lux;
			public int Range;
			public Color Color;
		}

		private sealed class Lit
		{
			public Light2D Light;
			public Shown Shown;
		}

		private static readonly Dictionary<int, Lit> lit = new Dictionary<int, Lit>();
		private static readonly Stack<Light2D> free = new Stack<Light2D>();
		private static readonly List<FireState> fires = new List<FireState>();
		private static readonly List<int> gone = new List<int>();
		private static readonly HashSet<int> keep = new HashSet<int>();
		private static Game owner;
		private static bool enabled;

		/// <summary>Whether <see cref="Enable"/> has run.</summary>
		public static bool Enabled
		{
			get { return enabled; }
		}

		/// <summary>Lights currently lit.</summary>
		public static int Count
		{
			get { return lit.Count; }
		}

		/// <summary>
		/// Start lighting fires. Needs <see cref="Combustion.Install"/> (which installs the per-tick
		/// binder this runs from). Idempotent; call from a mod's OnLoad.
		/// </summary>
		public static void Enable()
		{
			if (enabled)
			{
				return;
			}
			SimExtFrame.Bound += Update;
			enabled = true;
		}

		private static void Update()
		{
			if (!ReferenceEquals(owner, Game.Instance))
			{
				// The old world's light objects went with its scene.
				lit.Clear();
				free.Clear();
				owner = Game.Instance;
			}
			fires.Clear();
			Fires.GetActive(fires);
			if (fires.Count == 0 && lit.Count == 0)
			{
				return;
			}
			int max = MaxLights > 0 ? MaxLights : 0;
			if (fires.Count > max)
			{
				fires.Sort((a, b) => b.Intensity.CompareTo(a.Intensity));
				fires.RemoveRange(max, fires.Count - max);
			}

			keep.Clear();
			for (int i = 0; i < fires.Count; i++)
			{
				FireState f = fires[i];
				keep.Add(f.Cell);
				var want = new Shown
				{
					Lux = Mathf.RoundToInt(LuxAtFullFlame * f.Intensity),
					Range = Mathf.Max(1, Mathf.RoundToInt(Mathf.Lerp(RangeAtSmallestFlame,
						RangeAtFullFlame, f.Intensity))),
					Color = FireLook.FlameColor(f),
				};
				Lit l;
				if (!lit.TryGetValue(f.Cell, out l) || l.Light == null)
				{
					Light2D light = Take(f.Cell);
					if (light == null)
					{
						continue;
					}
					l = new Lit { Light = light };
					lit[f.Cell] = l;
					Apply(l, want);
				}
				else if (Differs(l.Shown, want))
				{
					Apply(l, want);
				}
			}

			gone.Clear();
			foreach (KeyValuePair<int, Lit> kv in lit)
			{
				if (!keep.Contains(kv.Key))
				{
					gone.Add(kv.Key);
				}
			}
			for (int i = 0; i < gone.Count; i++)
			{
				Lit l = lit[gone[i]];
				lit.Remove(gone[i]);
				if (l.Light != null)
				{
					l.Light.enabled = false;
					l.Light.gameObject.SetActive(false);
					free.Push(l.Light);
				}
			}
		}

		// A light is worth refreshing when it changes by a tenth or more, or its reach or colour
		// moves visibly; anything finer is a light-grid recompute nobody can see.
		private static bool Differs(Shown a, Shown b)
		{
			if (a.Range != b.Range)
			{
				return true;
			}
			if (Mathf.Abs(a.Lux - b.Lux) > Mathf.Max(10, a.Lux / 10))
			{
				return true;
			}
			return Mathf.Abs(a.Color.r - b.Color.r) + Mathf.Abs(a.Color.g - b.Color.g)
				+ Mathf.Abs(a.Color.b - b.Color.b) > 0.06f;
		}

		private static void Apply(Lit l, Shown want)
		{
			Light2D light = l.Light;
			light.Lux = want.Lux;
			light.Range = want.Range;
			light.Color = want.Color;
			light.overlayColour = want.Color;
			l.Shown = want;
			light.FullRefresh();
		}

		private static Light2D Take(int cell)
		{
			Vector3 pos = Grid.CellToPosCCC(cell, Grid.SceneLayer.FXFront);
			Light2D light = null;
			while (free.Count > 0 && light == null)
			{
				light = free.Pop();
			}
			if (light != null)
			{
				light.transform.SetPosition(pos);
				light.gameObject.SetActive(true);
				light.enabled = true;
				light.RefreshShapeAndPosition();
				return light;
			}
			// The position is set BEFORE the component exists: Light2D takes its origin cell from
			// its transform when it spawns.
			var go = new GameObject("OniFramework.FireLight");
			go.transform.SetPosition(pos);
			light = go.AddComponent<Light2D>();
			light.shape = LightShape.Circle;
			light.drawOverlay = true;
			light.Offset = Vector2.zero;
			return light;
		}
	}
}
