using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// The handful of numbers a planet's sky needs: where on the planet the colony stands, how its
	/// axis leans, and the shape and length of its year.
	///
	/// PORTED FROM STATIONEERS' ORBITAL SIMULATION, reduced to what a colony standing at one place
	/// can observe. Stationeers runs every body of a system through Kepler's equation
	/// (<c>Orbit.GetLocalPosition</c>, <c>Orbit.CalculateTrueAnomaly</c>), spins the player's body on
	/// a tilted axis (<c>RotatingCelestialBody</c>) and reads the sun's direction off the result as
	/// <c>OrbitalSimulation.WorldSunVector</c>. For one observer on one planet that whole scene
	/// graph reduces to the closed-form solar position -- declination from the season, hour angle
	/// from the time of day -- and the Kepler solve for the season is kept exactly as Stationeers
	/// wrote it. See <see cref="SunPath"/> for what is and is not kept, and why.
	/// </summary>
	public struct PlanetOrbit
	{
		/// <summary>Where the colony stands, degrees north of the equator. Stationeers' Mars2 lands at 13.5.</summary>
		public float LatitudeDegrees;

		/// <summary>
		/// The axial tilt, degrees. Stationeers' Mars2 declares its axis as the vector
		/// (0.436, 0.9, 0), which is 25.85 degrees off vertical; real Mars is 25.19.
		/// </summary>
		public float ObliquityDegrees;

		/// <summary>
		/// How many ONI cycles one year lasts. At or below zero the season never moves and the sun
		/// keeps the declination of <see cref="SolarLongitudeAtCycleZeroDegrees"/> forever.
		/// </summary>
		public float YearCycles;

		/// <summary>Orbital eccentricity, 0..1. Stationeers' <c>celestialbodies.xml</c> gives Mars 0.0935.</summary>
		public float Eccentricity;

		/// <summary>The season (solar longitude, degrees) at which the planet is closest to its star.</summary>
		public float PerihelionSolarLongitudeDegrees;

		/// <summary>The season a new game starts in. 0 is the northern spring equinox.</summary>
		public float SolarLongitudeAtCycleZeroDegrees;

		/// <summary>
		/// When in the 600 s cycle the sun is highest, 0..1. <see cref="SunPath.DefaultSolarNoonFraction"/>
		/// is the middle of ONI's own daytime, so a planet's night centres on the default schedule's
		/// bedtime.
		/// </summary>
		public float SolarNoonFraction;
	}

	/// <summary>Where a planet's sun is at one instant, and what that day looks like.</summary>
	public struct SunState
	{
		/// <summary>Degrees above the horizon; negative at night.</summary>
		public float ElevationDegrees;

		/// <summary>Degrees clockwise from north: 90 is east, 270 is west.</summary>
		public float AzimuthDegrees;

		/// <summary>The sun's declination today, degrees.</summary>
		public float DeclinationDegrees;

		/// <summary>The season, as solar longitude in degrees: 0 northern spring, 90 northern summer.</summary>
		public float SolarLongitudeDegrees;

		/// <summary>Degrees from local noon; negative in the morning.</summary>
		public float HourAngleDegrees;

		/// <summary>
		/// Sunlight relative to the planet's MEAN distance, <c>(a/r)^2</c> -- Stationeers'
		/// <c>SolarConstant / distance^2</c> with the world's own sunlight trait standing in for the
		/// constant at the mean distance. Mars' 0.0935 eccentricity swings it from 0.83 to 1.22.
		/// </summary>
		public float DistanceFactor;

		/// <summary><see cref="DistanceFactor"/> at perihelion, which is the most it ever reaches.</summary>
		public float MaxDistanceFactor;

		/// <summary>How much of today's cycle the sun is up, 0..1.</summary>
		public float DayFraction;

		/// <summary>Cycle fraction of today's sunrise. Meaningless when <see cref="DayFraction"/> is 0 or 1.</summary>
		public float SunriseFraction;

		/// <summary>Cycle fraction of today's sunset. Meaningless when <see cref="DayFraction"/> is 0 or 1.</summary>
		public float SunsetFraction;

		/// <summary>
		/// The direction toward the sun in the grid plane, east (x max) positive -- the east
		/// component of the unit vector to the sun. Not normalised within the plane.
		/// </summary>
		public float DirectionX;

		/// <summary>The upward component of the unit vector to the sun, which is also sin(elevation).</summary>
		public float DirectionY;

		/// <summary>
		/// How strongly a flat surface is lit, 0..1: sin(elevation), zero with the sun down. This is
		/// what replaces vanilla's <c>sin(pi * dayFraction)</c>, which is the same quantity for a sun
		/// that passes straight overhead at the equator.
		/// </summary>
		public float SunFraction
		{
			get { return DirectionY > 0f ? (DirectionY < 1f ? DirectionY : 1f) : 0f; }
		}

		/// <summary>Whether the sun is above the horizon.</summary>
		public bool IsUp
		{
			get { return ElevationDegrees > 0f; }
		}
	}

	/// <summary>
	/// A sun that rises, crosses and sets on a planet's own schedule, and the three places that
	/// schedule has to reach: the light the game hands its solar panels and plants, the direct beam
	/// the custom SimDLL shades with, and the ambient temperature <see cref="PlanetaryEnvironment"/>
	/// pushes.
	///
	/// WHAT VANILLA ALREADY HAD. <c>TimeOfDay.UpdateSunlightIntensity</c> sets every world's
	/// <c>currentSunlightIntensity</c> to <c>sin(pi * f)</c> times its sunlight trait, with
	/// <c>f</c> running 0..1 across the first 87.5 % of the cycle and the last 12.5 % dark. That is
	/// a gradual day already -- it is the elevation of a sun passing straight overhead -- but every
	/// world gets the same one, it has no direction, and its night is fixed at 75 s. This replaces
	/// the number for a registered world and adds the direction; it does not touch the clock, the
	/// schedules, or anything that calls <c>GameClock.IsNighttime</c>.
	///
	/// DIVERGENCE REGISTER against Stationeers:
	/// <code>
	/// OrbitalSimulation.SetAllBodies (scene graph)   closed-form solar position    STRUCTURAL: one observer, 2D grid
	/// Orbit.CalculateTrueAnomaly (Newton, 1e-4, 100) same, same constants           MATCH
	/// SolarConstant / distance^2                     trait * (a/r)^2                MATCH (trait = mean distance)
	/// RotatingCelestialBody day length (1.0275 d)    one ONI cycle per sol          STRUCTURAL: GameClock owns the day
	/// year = orbit period / sidereal day (668.6)     YearCycles (Mars: 100)         PREFERENCE
	/// noon moves with the equation of time           fixed SolarNoonFraction        PREFERENCE
	/// season frame from axis vector x orbit elements PerihelionSolarLongitudeDegrees given directly -- UNVERIFIED that
	///                                                Stationeers' own frame puts Mars' perihelion at real Mars' 250.87
	/// SolarPanelArm raycasts along WorldSunVector    kSetWorldSun beam field        STRUCTURAL: consumers are cells
	/// 3D sun vector                                  east/up only; north dims lux   STRUCTURAL: nothing shades out of plane
	/// eclipse by raycast (OrbitalSimulation)         TimeOfDay.isEclipse zeroes it  STRUCTURAL: ONI owns eclipses
	/// </code>
	///
	/// NOT INSTALLED BY DEFAULT, like every patch in this assembly: <see cref="Install"/> opts into
	/// the light, <see cref="InstallLightPatch"/> into shading vanilla's <c>Grid.LightIntensity</c>,
	/// and <see cref="PlanetaryEnvironment.Install"/>'s sweep drives <see cref="Update"/>.
	/// </summary>
	public static class SunPath
	{
		/// <summary>The middle of ONI's daytime: 0.875 of the cycle is day, and this is half of it.</summary>
		public const float DefaultSolarNoonFraction = 0.4375f;

		/// <summary>
		/// How far a world's sun direction has to move before the sweep sends it again. The sun
		/// turns 0.6 degrees a second, about 0.002 of a unit vector per 200 ms sweep, so a moving sun
		/// is sent every sweep and a stopped one (a paused game) is sent never.
		/// </summary>
		public const float MinimumPushDelta = 1e-4f;

		// `Orbit.CalculateTrueAnomaly`'s own tolerance and iteration cap.
		private const double KeplerTolerance = 0.0001;
		private const int KeplerIterations = 100;
		private const double Deg = Math.PI / 180.0;

		private static readonly Dictionary<int, PlanetOrbit> orbitByWorldId =
			new Dictionary<int, PlanetOrbit>();
		private static PlanetOrbit fallbackOrbit;
		private static bool haveFallbackOrbit;
		private static readonly Dictionary<int, Vector2> lastPushed = new Dictionary<int, Vector2>();
		private static bool installed;
		private static bool lightPatchInstalled;
		private static bool warnedNoSun;
		private static byte[] beam;
		private static readonly bool[] sunByWorldId = new bool[256];
		private static AccessTools.FieldRef<TimeOfDay, bool> isEclipse;

		/// <summary>
		/// Where the sun is on a planet at a moment in its game, given as cycles since the game began
		/// (<see cref="CurrentTimeInCycles"/>). Pure: no game state is read, so a test, a UI or a
		/// sensor can ask about any moment.
		/// </summary>
		public static SunState Evaluate(PlanetOrbit orbit, double timeInCycles)
		{
			SunState s = default(SunState);
			double e = orbit.Eccentricity < 0f ? 0.0 : (orbit.Eccentricity > 0.99f ? 0.99 : orbit.Eccentricity);
			double lp = orbit.PerihelionSolarLongitudeDegrees * Deg;

			// The season. The start is given as a solar longitude because that is what a player or a
			// designer thinks in; the orbit runs on mean anomaly, so it is converted once.
			double nu0 = orbit.SolarLongitudeAtCycleZeroDegrees * Deg - lp;
			double e0 = 2.0 * Math.Atan2(Math.Sqrt(1.0 - e) * Math.Sin(nu0 / 2.0),
				Math.Sqrt(1.0 + e) * Math.Cos(nu0 / 2.0));
			double m0 = e0 - e * Math.Sin(e0);
			double m = orbit.YearCycles > 0f ? m0 + 2.0 * Math.PI * (timeInCycles / orbit.YearCycles) : m0;
			double nu = TrueAnomaly(m, e);
			double ls = Wrap360((nu + lp) / Deg);
			double oneMinusE2 = 1.0 - e * e;
			double inverseR = (1.0 + e * Math.Cos(nu)) / oneMinusE2;

			double phi = orbit.LatitudeDegrees * Deg;
			double eps = orbit.ObliquityDegrees * Deg;
			double delta = Math.Asin(Math.Sin(eps) * Math.Sin(ls * Deg));

			// The day. One cycle is one sol and the hour angle runs from the planet's own noon.
			double fraction = timeInCycles - Math.Floor(timeInCycles);
			double h = 2.0 * Math.PI * (fraction - orbit.SolarNoonFraction);
			h -= 2.0 * Math.PI * Math.Floor((h + Math.PI) / (2.0 * Math.PI));

			double sinEl = Math.Sin(phi) * Math.Sin(delta) + Math.Cos(phi) * Math.Cos(delta) * Math.Cos(h);
			double east = -Math.Cos(delta) * Math.Sin(h);
			double north = Math.Cos(phi) * Math.Sin(delta) - Math.Sin(phi) * Math.Cos(delta) * Math.Cos(h);

			s.ElevationDegrees = (float)(Math.Asin(Clamp(sinEl, -1.0, 1.0)) / Deg);
			s.AzimuthDegrees = (float)Wrap360(Math.Atan2(east, north) / Deg);
			s.DeclinationDegrees = (float)(delta / Deg);
			s.SolarLongitudeDegrees = (float)ls;
			s.HourAngleDegrees = (float)(h / Deg);
			s.DistanceFactor = (float)(inverseR * inverseR);
			s.MaxDistanceFactor = (float)(1.0 / ((1.0 - e) * (1.0 - e)));
			s.DirectionX = (float)east;
			s.DirectionY = (float)sinEl;

			// Sunrise and sunset from cos(H0) = -tan(latitude) tan(declination). Past +-1 the sun
			// never sets or never rises that day.
			double cosH0 = -Math.Tan(phi) * Math.Tan(delta);
			if (cosH0 <= -1.0)
			{
				s.DayFraction = 1f;
			}
			else if (cosH0 >= 1.0)
			{
				s.DayFraction = 0f;
			}
			else
			{
				double h0 = Math.Acos(cosH0);
				s.DayFraction = (float)(h0 / Math.PI);
				s.SunriseFraction = (float)Wrap01(orbit.SolarNoonFraction - h0 / (2.0 * Math.PI));
				s.SunsetFraction = (float)Wrap01(orbit.SolarNoonFraction + h0 / (2.0 * Math.PI));
			}
			return s;
		}

		/// <summary>
		/// Stationeers' <c>Orbit.CalculateTrueAnomaly</c>, kept line for line: Newton's method on
		/// Kepler's equation from <c>E = M</c>, stopping when a step moves less than 1e-4 -- and
		/// returning the estimate from BEFORE that last step, as Stationeers does -- then the
		/// half-angle form for the true anomaly.
		/// </summary>
		public static double TrueAnomaly(double meanAnomaly, double eccentricity)
		{
			double ecc = meanAnomaly;
			for (int i = 0; i < KeplerIterations; i++)
			{
				double f = ecc - eccentricity * Math.Sin(ecc) - meanAnomaly;
				double fp = 1.0 - eccentricity * Math.Cos(ecc);
				double next = ecc - f / fp;
				if (Math.Abs(next - ecc) < KeplerTolerance)
				{
					break;
				}
				ecc = next;
			}
			return 2.0 * Math.Atan2(Math.Sqrt(1.0 + eccentricity) * Math.Sin(ecc / 2.0),
				Math.Sqrt(1.0 - eccentricity) * Math.Cos(ecc / 2.0));
		}

		/// <summary>
		/// Cycles since the game began, with the fraction: the clock <see cref="Evaluate"/> runs on.
		/// Zero before <c>GameClock</c> exists.
		/// </summary>
		public static double CurrentTimeInCycles()
		{
			if (GameClock.Instance == null)
			{
				return 0.0;
			}
			return GameClock.Instance.GetCycle() + (double)GameClock.Instance.GetCurrentCycleAsPercentage();
		}

		// ------------------------------------------------------------------ registration

		/// <summary>
		/// Gives a world a sun path. Same lifetime as <see cref="PlanetaryEnvironment.Register"/>:
		/// keyed on <c>WorldContainer.id</c>, not serialised, re-registered by the mod after a load.
		/// </summary>
		public static void Register(WorldContainer world, PlanetOrbit orbit)
		{
			if (world == null)
			{
				return;
			}
			orbitByWorldId[world.id] = orbit;
			lastPushed.Remove(world.id);
			RebuildWorldFlags();
		}

		/// <summary>The sun path every world without its own follows -- the single-world and canvas case.</summary>
		public static void RegisterFallback(PlanetOrbit orbit)
		{
			fallbackOrbit = orbit;
			haveFallbackOrbit = true;
			lastPushed.Remove(int.MinValue);
			RebuildWorldFlags();
		}

		/// <summary>Takes a world's sun path away, and its sun out of the sim.</summary>
		public static void Unregister(WorldContainer world)
		{
			if (world == null)
			{
				return;
			}
			orbitByWorldId.Remove(world.id);
			lastPushed.Remove(world.id);
			RebuildWorldFlags();
			int index = PlanetaryEnvironment.SimWorldIndex(world);
			if (index >= 0)
			{
				ClearDirection(index);
			}
		}

		/// <summary>Forgets every registration. The sim keeps whatever it was last sent.</summary>
		public static void Clear()
		{
			orbitByWorldId.Clear();
			haveFallbackOrbit = false;
			fallbackOrbit = default(PlanetOrbit);
			lastPushed.Clear();
			RebuildWorldFlags();
		}

		/// <summary>A world's sun path, or the fallback's. A null world asks for the fallback alone.</summary>
		public static bool TryGetOrbit(WorldContainer world, out PlanetOrbit orbit)
		{
			if (world != null && orbitByWorldId.TryGetValue(world.id, out orbit))
			{
				return true;
			}
			orbit = fallbackOrbit;
			return haveFallbackOrbit;
		}

		/// <summary>Where a world's sun is right now. False for a world with no sun path.</summary>
		public static bool TryGetState(WorldContainer world, out SunState state)
		{
			PlanetOrbit orbit;
			if (!TryGetOrbit(world, out orbit))
			{
				state = default(SunState);
				return false;
			}
			state = Evaluate(orbit, CurrentTimeInCycles());
			return true;
		}

		/// <summary>
		/// Sends every registered world's current sun direction to the sim, where it moved. Driven by
		/// <see cref="PlanetaryEnvironment.Install"/>'s sweep; public for a caller with its own
		/// schedule.
		/// </summary>
		public static void Update()
		{
			if (orbitByWorldId.Count == 0 && !haveFallbackOrbit)
			{
				return;
			}
			if (GameClock.Instance == null)
			{
				return;
			}
			double t = CurrentTimeInCycles();
			if (haveFallbackOrbit)
			{
				PushState(int.MinValue, -1, Evaluate(fallbackOrbit, t));
			}
			if (orbitByWorldId.Count > 0 && ClusterManager.Instance != null)
			{
				List<WorldContainer> worlds = ClusterManager.Instance.WorldContainers;
				for (int i = 0; i < worlds.Count; i++)
				{
					PlanetOrbit orbit;
					if (worlds[i] != null && orbitByWorldId.TryGetValue(worlds[i].id, out orbit))
					{
						PushState(worlds[i].id, i, Evaluate(orbit, t));
					}
				}
			}
			if (lightPatchInstalled)
			{
				RefreshBeam();
			}
		}

		private static void PushState(int key, int simWorldIndex, SunState state)
		{
			Vector2 dir = new Vector2(state.DirectionX, state.DirectionY);
			Vector2 last;
			if (lastPushed.TryGetValue(key, out last) &&
				Mathf.Abs(dir.x - last.x) + Mathf.Abs(dir.y - last.y) < MinimumPushDelta)
			{
				return;
			}
			lastPushed[key] = dir;
			SetDirection(simWorldIndex, state.DirectionX, state.DirectionY);
		}

		// ------------------------------------------------------------------ the sim

		/// <summary>
		/// Sends one world's sun direction straight to the sim (<c>kSetWorldSun</c>): the vector toward
		/// the sun in the grid plane, east positive, up positive. A negative index sets the fallback.
		/// The low-level half of <see cref="Register"/>, for a rig or a mod with its own sky.
		/// </summary>
		public static void SetDirection(int simWorldIndex, float dirX, float dirY)
		{
			Send(simWorldIndex, dirX, dirY, 1);
		}

		/// <summary>Forgets one world's sun in the sim, so its solar terms read the sky view again.</summary>
		public static void ClearDirection(int simWorldIndex)
		{
			Send(simWorldIndex, 0f, 0f, 0);
		}

		/// <summary>
		/// The direction the SIM holds for a world, normalised -- read out of the DLL, so a caller can
		/// tell a sun the sim has from one it meant to send. False with no sun, or on a SimDLL
		/// without the sun extension.
		/// </summary>
		public static unsafe bool TryReadSimDirection(int simWorldIndex, out float dirX, out float dirY)
		{
			float x = 0f;
			float y = 0f;
			dirX = 0f;
			dirY = 0f;
			try
			{
				if (SIM_ExtWorldSun(simWorldIndex, &x, &y) != 1)
				{
					return false;
				}
			}
			catch (EntryPointNotFoundException)
			{
				WarnNoSun();
				return false;
			}
			dirX = x;
			dirY = y;
			return true;
		}

		/// <summary>
		/// Copies the sim's direct-beam field into <paramref name="buffer"/>, growing it as needed: one
		/// byte per cell in <c>Grid</c> order, exposure * 255, zero on worlds with no sun. False on a
		/// SimDLL without the field.
		/// </summary>
		public static unsafe bool TryCopyBeam(ref byte[] buffer)
		{
			try
			{
				int n = SIM_ExtCopySunBeam(null, 0);
				if (n <= 0)
				{
					return false;
				}
				if (buffer == null || buffer.Length != n)
				{
					buffer = new byte[n];
				}
				fixed (byte* p = buffer)
				{
					return SIM_ExtCopySunBeam(p, n) == n;
				}
			}
			catch (EntryPointNotFoundException)
			{
				WarnNoSun();
				return false;
			}
		}

		/// <summary>
		/// Refreshes the copy <see cref="BeamAt"/> and the light patch read. The sweep calls it every
		/// 200 ms once <see cref="InstallLightPatch"/> is in; a caller without the patch calls it
		/// before reading.
		/// </summary>
		public static bool RefreshBeam()
		{
			return TryCopyBeam(ref beam);
		}

		/// <summary>The direct beam at a cell as of the last <see cref="RefreshBeam"/>, 0..255.</summary>
		public static byte BeamAt(int cell)
		{
			return beam != null && cell >= 0 && cell < beam.Length ? beam[cell] : (byte)0;
		}

		private static unsafe void Send(int simWorldIndex, float dirX, float dirY, int enabled)
		{
			byte[] payload = new byte[16];
			Buffer.BlockCopy(BitConverter.GetBytes(simWorldIndex), 0, payload, 0, 4);
			Buffer.BlockCopy(BitConverter.GetBytes(dirX), 0, payload, 4, 4);
			Buffer.BlockCopy(BitConverter.GetBytes(dirY), 0, payload, 8, 4);
			Buffer.BlockCopy(BitConverter.GetBytes(enabled), 0, payload, 12, 4);
			try
			{
				fixed (byte* msg = payload)
				{
					global::Sim.SIM_HandleMessage(OniExtMessages.SetWorldSun, payload.Length, msg);
				}
			}
			catch (EntryPointNotFoundException)
			{
				WarnNoSun();
			}
		}

		private static void WarnNoSun()
		{
			if (warnedNoSun)
			{
				return;
			}
			warnedNoSun = true;
			Debug.LogWarning("[OniFramework] SunPath: this SimDLL has no direct beam "
				+ "(SIM_ExtWorldSun / SIM_ExtCopySunBeam), so planets keep vertical shade. "
				+ "Needs the custom SimDLL with the sun extension.");
		}

		[DllImport("SimDLL")]
		private static extern unsafe int SIM_ExtWorldSun(int worldIndex, float* dirX, float* dirY);

		[DllImport("SimDLL")]
		private static extern unsafe int SIM_ExtCopySunBeam(byte* buffer, int capacity);

		// ------------------------------------------------------------------ the game's light

		/// <summary>
		/// Puts registered worlds' light on their own sun: a postfix on
		/// <c>TimeOfDay.UpdateSunlightIntensity</c> that overwrites a registered world's
		/// <c>currentSunlightIntensity</c> with its sunlight trait times sin(elevation) times
		/// <see cref="SunState.DistanceFactor"/>, and zero during an eclipse, exactly as vanilla
		/// zeroes it. That one number already reaches the sim (<c>NewGameFrame</c>), solar panels and
		/// plants (<c>Grid.LightIntensity</c>), and the sim's solar heating. Idempotent.
		/// </summary>
		public static void Install(Harmony harmony)
		{
			if (harmony == null)
			{
				throw new ArgumentNullException("harmony");
			}
			if (installed)
			{
				return;
			}
			isEclipse = AccessTools.FieldRefAccess<TimeOfDay, bool>("isEclipse");
			// Declared in the patch table.
			// Declare resolves and patches in one call, so the missing-target throw now follows
			// the isEclipse accessor above instead of preceding it.
			if (!PatchTable.Declare(harmony.Id, typeof(TimeOfDay), "UpdateSunlightIntensity", null,
				PatchKind.Postfix, typeof(SunPath), "UpdateSunlightIntensityPostfix"))
			{
				throw new InvalidOperationException(
					"SunPath.Install could not find TimeOfDay.UpdateSunlightIntensity. Without it a "
					+ "registered planet's light would stay on vanilla's sun while its temperature "
					+ "and shade followed its own, so this throws rather than splitting the day.");
			}
			installed = true;
		}

		private static void UpdateSunlightIntensityPostfix(TimeOfDay __instance)
		{
			if ((orbitByWorldId.Count == 0 && !haveFallbackOrbit) || ClusterManager.Instance == null ||
				GameClock.Instance == null)
			{
				return;
			}
			bool eclipse = isEclipse != null && __instance != null && isEclipse(__instance);
			double t = CurrentTimeInCycles();
			foreach (WorldContainer world in ClusterManager.Instance.WorldContainers)
			{
				PlanetOrbit orbit;
				if (world == null || !TryGetOrbit(world, out orbit))
				{
					continue;
				}
				SunState s = Evaluate(orbit, t);
				world.currentSunlightIntensity = eclipse
					? 0f
					: (float)world.sunlight * s.SunFraction * s.DistanceFactor;
			}
		}

		/// <summary>
		/// Shades vanilla's <c>Grid.LightIntensity</c> with the direct beam on worlds with a sun path,
		/// so a solar panel in a cliff's morning shadow makes nothing although its column to the sky is
		/// clear. Every other world, and every caller of <c>Grid.ExposedToSunlight</c> (which means
		/// "open to the sky" to telescopes, rocket placement and more), is untouched. Opt-in and
		/// idempotent; implies <see cref="RefreshBeam"/> on every sweep.
		///
		/// UNVERIFIED LIVE, AND THE REASON IT IS A SEPARATE SWITCH: the getter is a three-line struct
		/// indexer, the kind of method a JIT inlines into its callers, and an inlined call site does
		/// not go through a Harmony detour. A rig has to show a vanilla consumer seeing the shade
		/// before anything is built on it.
		/// </summary>
		public static void InstallLightPatch(Harmony harmony)
		{
			if (harmony == null)
			{
				throw new ArgumentNullException("harmony");
			}
			if (lightPatchInstalled)
			{
				return;
			}
			// IlSensitive: the prefix re-implements the indexer's body (beam for exposedToSunlight)
			// and returns false, so a changed body must be re-read.
			if (!PatchTable.Declare(harmony.Id, typeof(Grid.LightIntensityIndexer), "Item", null,
				PatchKind.Prefix, typeof(SunPath), "LightIntensityPrefix", PatchFlags.IlSensitive,
				methodType: MethodType.Getter))
			{
				throw new InvalidOperationException(
					"SunPath.InstallLightPatch could not find Grid.LightIntensityIndexer's indexer.");
			}
			lightPatchInstalled = true;
		}

		private static bool LightIntensityPrefix(int i, ref int __result)
		{
			byte[] b = beam;
			if (b == null || i < 0 || i >= b.Length)
			{
				return true;
			}
			int worldId = Grid.WorldIdx[i];
			if (worldId >= sunByWorldId.Length || !sunByWorldId[worldId])
			{
				return true;
			}
			WorldContainer world = ClusterManager.Instance != null
				? ClusterManager.Instance.GetWorld(worldId)
				: null;
			float lux = world != null ? world.currentSunlightIntensity
				: Game.Instance.currentFallbackSunlightIntensity;
			__result = (int)(b[i] / 255f * lux) + Grid.LightCount[i];
			return false;
		}

		private static void RebuildWorldFlags()
		{
			for (int i = 0; i < sunByWorldId.Length; i++)
			{
				sunByWorldId[i] = haveFallbackOrbit;
			}
			foreach (int id in orbitByWorldId.Keys)
			{
				if (id >= 0 && id < sunByWorldId.Length)
				{
					sunByWorldId[id] = true;
				}
			}
		}

		private static double Clamp(double v, double lo, double hi)
		{
			return v < lo ? lo : (v > hi ? hi : v);
		}

		private static double Wrap360(double degrees)
		{
			double d = degrees % 360.0;
			return d < 0.0 ? d + 360.0 : d;
		}

		private static double Wrap01(double f)
		{
			return f - Math.Floor(f);
		}
	}
}
