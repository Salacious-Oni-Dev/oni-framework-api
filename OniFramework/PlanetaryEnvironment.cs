using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// What a world's environment IS: how cold the sky is, how much sun reaches the ground, and
	/// what the surface atmosphere is held at. One record per world, pushed to the custom SimDLL
	/// as <c>kSetWorldEnvironment</c>.
	///
	/// Every field is inert at zero and the sim's default record is all zeroes, so a world that
	/// is never given one behaves exactly as ONI always has.
	/// </summary>
	public struct WorldEnvironment
	{
		/// <summary>
		/// The temperature a building on this world radiates into. At or below zero the sim falls
		/// back to the one global scalar <see cref="Radiation.SetEnvironmentTemperature"/> sets,
		/// which is what keeps a single-asteroid game working unchanged.
		/// </summary>
		public float SinkKelvin;

		/// <summary>
		/// Solar flux reaching the ground at full sun, W/m². Earth is about 1000 at noon at sea
		/// level and 1361 above the atmosphere; Mars gets roughly 43 % of that.
		/// </summary>
		public float PeakIrradianceWPerM2;

		/// <summary>
		/// The illuminance this world reports at full sun, in lux -- its
		/// <c>WorldContainer.sunlight</c> fixed trait. The sim divides the lux it is handed every
		/// frame by this to get the instantaneous fraction, so the day/night cycle and eclipses
		/// cost the managed side nothing per tick. <see cref="ForWorld"/> fills it in.
		/// </summary>
		public float FullSunLux;

		/// <summary>
		/// How much of the incident flux a fully sky-exposed CELL absorbs, 0..1. A building uses
		/// its own emissivity instead (Kirchhoff), so there is no second knob to keep in step.
		/// 0 switches solar heating off.
		/// </summary>
		public float SolarAbsorptivity;

		/// <summary>Surface pressure the boundary holds sky-exposed cells at, kPa. 0 switches the boundary off.</summary>
		public float SurfacePressureKPa;

		/// <summary>The boundary's target temperature. At or below zero the sim uses <see cref="SinkKelvin"/>.</summary>
		public float BoundaryTemperatureK;

		/// <summary>
		/// How much of the gap a fully exposed cell closes each substep, 0..1, capped by the sim
		/// at <see cref="MaxBoundaryRate"/>. It is a coupling strength, not a speed limit on the
		/// planet: a rate of 1 would make a surface cell a constant rather than a boundary, and
		/// nothing the colony did to it would survive the same substep.
		/// </summary>
		public float BoundaryRate;

		/// <summary>The element the boundary supplies. <see cref="SimHashes.Void"/> switches it off.</summary>
		public SimHashes BoundaryElement;
	}

	/// <summary>
	/// A planet's diurnal temperature, as a shape rather than a script.
	///
	/// PORTED FROM STATIONEERS, from <c>PlanetaryAtmosphereSimulation.CacheTemperatureCurveOffsets</c>,
	/// which builds its worlds' ambient temperature as a SUM OF CURVE OFFSETS keyed on the solar
	/// angle rather than by integrating anything:
	///
	/// <code>
	/// T = SolarAngleCurve(angle)          // the world's own base curve
	///   + WeatherOffset(angle)            // only while a weather event runs
	///   + SolarDistanceOffset(angle, solarEnergyPercent)
	///   + GHGOffset(angle, greenhouseIndex)
	///   + DensityOffset(angle, mmolPerLitre)
	///   + LatentOffset                    // its own phase changes
	///   + ExternalInputOffset             // the player's heat -- always 0, see below
	/// </code>
	///
	/// with every offset but the base a PAIR of curves: the day one below 70°, the night one
	/// above 110°, sine-eased between, as in Stationeers' planetary atmosphere.
	///
	/// WHAT THIS KEEPS AND WHAT IT DROPS. The shape that matters is a base curve plus a signed
	/// day/night offset, and that is what this carries. The solar-distance, greenhouse and
	/// weather terms are dropped because they are constants for a fixed world in a fixed orbit
	/// and fold into the two offsets; a mod that wants them varying can compute its own
	/// <see cref="Ambient"/> and push it. The latent term is dropped because ONI's own phase
	/// change happens in the grid, where the sim already accounts for it.
	///
	/// THE ANGLE IS OURS, NOT STATIONEERS'. Stationeers keys on the sun's angle from vertical;
	/// ONI gives us <c>TimeOfDay</c>'s <c>sin(pi * dayFraction)</c>, which is the sun's ELEVATION
	/// and is 0 for the whole night rather than running on to 180°. The mapping is
	/// <c>s = cos(angle)</c> for the daylit half, so Stationeers' 70°..110° blend band becomes
	/// <c>s</c> from 0 to <c>sin(20°)</c> -- which is what <see cref="TwilightFraction"/> is.
	/// </summary>
	public struct PlanetProfile
	{
		/// <summary>The base curve at full sun. Stationeers' Mars reads 261 K here.</summary>
		public float NoonKelvin;

		/// <summary>The base curve with the sun down. Stationeers' Mars reads 240 K.</summary>
		public float MidnightKelvin;

		/// <summary>
		/// Everything the atmosphere itself adds in daylight -- Stationeers' density and
		/// greenhouse offsets, summed. Its Mars works out near +16 K at its own thin density.
		/// </summary>
		public float DayOffsetKelvin;

		/// <summary>The same offsets at night, which for a thin atmosphere are strongly negative: Mars near -26 K.</summary>
		public float NightOffsetKelvin;

		/// <summary>Solar flux at the ground at full sun, W/m².</summary>
		public float PeakIrradianceWPerM2;

		/// <summary>How much of that a bare surface cell absorbs, 0..1.</summary>
		public float SolarAbsorptivity;

		/// <summary>Surface pressure, kPa. Stationeers' Mars is 2.47 at its day curve.</summary>
		public float SurfacePressureKPa;

		/// <summary>What the surface atmosphere is made of.</summary>
		public SimHashes SurfaceElement;

		/// <summary>How strongly a sky-exposed cell is coupled to it. See <see cref="WorldEnvironment.BoundaryRate"/>.</summary>
		public float BoundaryRate;

		/// <summary>
		/// The planet's ambient temperature at a given sun fraction (0 at night, 1 at noon).
		/// </summary>
		public float Ambient(float sunFraction)
		{
			float s = sunFraction < 0f ? 0f : (sunFraction > 1f ? 1f : sunFraction);
			float baseK = Mathf.Lerp(MidnightKelvin, NoonKelvin, s);
			// Stationeers' own easing, on our axis: linear in the band, then the same
			// cosine/sine pair it uses to round both ends of the blend.
			float w = s / PlanetaryEnvironment.TwilightFraction;
			if (w > 1f)
			{
				w = 1f;
			}
			w = w < 0.5f ? (1f - Mathf.Cos(Mathf.PI * w * 0.5f)) : Mathf.Sin(Mathf.PI * w * 0.5f);
			return baseK + Mathf.Lerp(NightOffsetKelvin, DayOffsetKelvin, w);
		}

		/// <summary>
		/// The ambient temperature for a sun at a real elevation, which is the axis Stationeers
		/// itself keys on: <c>Vector3.Angle(Vector3.up, WorldSunVector)</c>, the zenith angle,
		/// running on past the horizon to 180 at the anti-noon.
		///
		/// Two things change against <see cref="Ambient"/>, and both move toward Stationeers. The
		/// base curve reads sin(elevation), so a sun that never climbs overhead -- every sun away
		/// from the subsolar latitude -- never reaches <see cref="NoonKelvin"/>. And the day/night
		/// blend runs across Stationeers' real 70..110 degree band, twenty degrees either side of
		/// the horizon, where <see cref="Ambient"/>'s sin-fraction axis cannot see below the horizon
		/// and so blends only the upper half. The easing is the same pair <see cref="Ambient"/> uses.
		/// </summary>
		public float AmbientAtElevation(float elevationDegrees)
		{
			float s = Mathf.Sin(elevationDegrees * Mathf.Deg2Rad);
			s = s < 0f ? 0f : (s > 1f ? 1f : s);
			float baseK = Mathf.Lerp(MidnightKelvin, NoonKelvin, s);
			float zenith = 90f - elevationDegrees;
			// 0 in full day (zenith <= 70), 1 in full night (zenith >= 110).
			float t = (zenith - 70f) / 40f;
			t = t < 0f ? 0f : (t > 1f ? 1f : t);
			// Toward DAY, on the same easing Ambient applies to its own day weight.
			float w = 1f - t;
			w = w < 0.5f ? (1f - Mathf.Cos(Mathf.PI * w * 0.5f)) : Mathf.Sin(Mathf.PI * w * 0.5f);
			return baseK + Mathf.Lerp(NightOffsetKelvin, DayOffsetKelvin, w);
		}
	}

	/// <summary>
	/// The API for Flagship 2's Dynamic Planet: give a world an environment, and read one back.
	///
	/// WHAT THE SIM CANNOT DO WITHOUT THIS. Vanilla ONI has no notion of an ambient environment
	/// at all -- the surface of an asteroid is vacuum, and vacuum there is the absence of a
	/// cell's contents rather than a place with a temperature. The custom SimDLL's
	/// <c>kSetWorldEnvironment</c> declares one per world and three native terms read it: the
	/// radiative sink a building sheds into, the sunlight cells and buildings absorb, and the
	/// boundary that holds a sky-exposed cell at the planet's own pressure and composition.
	/// This class is the only way to reach any of that: every native capability is exposed
	/// through the API.
	///
	/// THE HEAT SINK IS INFINITE BY DEFAULT, AND THE FINITE ONE IS A POLICY ON TOP.
	/// <see cref="ReservoirHeatCapacityKJPerK"/> switches it: set
	/// it and the sink warms by what the colony radiates into it, leave it at zero and the
	/// planet is a bottomless sink whose temperature is its own day's business.
	///
	/// Stationeers wrote that accumulator -- <c>ExternalInputEnergyOffset</c>, its temperature
	/// conversion and its save field all exist -- and then switched it off:
	/// <c>PlanetaryAtmosphereSimulation.AddEnergy</c> begins
	/// <c>if (!IsGlobalInteraction ...) return;</c> and <c>IsGlobalInteraction</c> is a get-only
	/// property returning the literal <c>false</c>. So a finite planet is not a port of anything;
	/// it is the question Stationeers declined, and the reason it is a flag rather than a
	/// decision is that the answer belongs to a live rig.
	/// </summary>
	public static class PlanetaryEnvironment
	{
		/// <summary>
		/// The sim's cap on <see cref="WorldEnvironment.BoundaryRate"/>
		/// (<c>ONI_MAX_WORLD_BOUNDARY_RATE</c>). A higher rate is clamped, not refused.
		///
		/// The stock value of <see cref="SimTunable.MaxWorldBoundaryRate"/>, a ceiling: it may be
		/// lowered, never raised, and the sim clamps to the live value. Read that with
		/// <c>SimTunables.GetFloat(SimTunable.MaxWorldBoundaryRate, MaxBoundaryRate)</c>.
		/// </summary>
		public const float MaxBoundaryRate = 0.5f;

		/// <summary>
		/// The sun fraction at which day fully replaces night in <see cref="PlanetProfile.Ambient"/>:
		/// <c>sin(20°)</c>, because Stationeers blends its day and night curves across the 40° of
		/// solar angle either side of the horizon.
		/// </summary>
		public const float TwilightFraction = 0.342f;

		/// <summary>
		/// Luminous efficacy of sunlight, lumens per watt, for turning ONI's lux traits into an
		/// irradiance. Daylight runs about 90-120 lm/W depending on how much of the sky is in
		/// it; 110 is the middle and is what <see cref="IrradianceFromLux"/> uses.
		///
		/// It is an approximation and is meant to be one: the point is that a world's sunlight
		/// trait and its solar heating should be the SAME statement about that world, rather than
		/// two numbers a mod author has to keep consistent by hand.
		/// </summary>
		public const float LumensPerWatt = 110f;

		/// <summary>
		/// How far a world's ambient temperature has to move before the sweep sends it again.
		///
		/// The sim forms the sun fraction ITSELF from the lux it is handed every frame, so the
		/// solar term needs nothing pushed at all; what this sweep maintains is the sink and the
		/// boundary temperature, which follow the ambient curve. A planet with a 60 K swing
		/// crosses this about 600 times a cycle against 3000 sim ticks, so most ticks send
		/// nothing and no visible step exists at a tenth of a kelvin.
		/// </summary>
		public const float MinimumPushKelvin = 0.1f;

		private static readonly Dictionary<int, WorldEnvironment> byWorld =
			new Dictionary<int, WorldEnvironment>();
		// Keyed on WorldContainer.id, NOT on the sim index. A world's id is what a save carries
		// and what survives a reload; the sim index is a position in a list that is rebuilt, and
		// registering against it would silently move a planet the first time the cluster changed
		// shape. The sweep resolves the index fresh every pass.
		private static readonly Dictionary<int, PlanetProfile> profileByWorldId =
			new Dictionary<int, PlanetProfile>();
		private static PlanetProfile fallbackProfile;
		private static bool haveFallbackProfile;
		private static readonly Dictionary<int, float> lastPushedAmbient =
			new Dictionary<int, float>();
		private static bool installed;
		private static WorldEnvironment fallback;
		private static bool haveFallback;
		private static double reservoirHeatCapacity;
		private static double reservoirKJ;
		private static double planetaryHeatCapacity;
		private static readonly Dictionary<int, double> latentKJByWorld =
			new Dictionary<int, double>();
		private static bool warnedNoLatent;
		private static double lastRadiatedKJ;
		private static bool haveLastRadiated;
		private static bool warnedNoSim;

		/// <summary>
		/// Watts per square metre implied by an illuminance in lux. Used to derive a world's
		/// irradiance from the <c>sunlight</c> fixed trait it already carries.
		/// </summary>
		public static float IrradianceFromLux(float lux)
		{
			return lux <= 0f ? 0f : lux / LumensPerWatt;
		}

		/// <summary>
		/// The index the sim knows a world by: its position in
		/// <c>ClusterManager.Instance.WorldContainers</c>, which is the list
		/// <c>SaveLoader</c> builds <c>DefineWorldOffsets</c> from.
		///
		/// NOT the world's own <c>id</c>, and not its active-region index. The region list skips
		/// undiscovered worlds (<c>Game.UnsafeSim200ms</c> builds one region per DISCOVERED
		/// container) so it diverges from the offsets the moment anything is hidden, and an id is
		/// only incidentally an index. Returns -1 when the cluster is not up yet.
		/// </summary>
		public static int SimWorldIndex(WorldContainer world)
		{
			if (world == null || ClusterManager.Instance == null)
			{
				return -1;
			}
			List<WorldContainer> worlds = ClusterManager.Instance.WorldContainers;
			for (int i = 0; i < worlds.Count; i++)
			{
				if (worlds[i] == world)
				{
					return i;
				}
			}
			return -1;
		}

		/// <summary>
		/// Builds a world's environment record from a profile and the world's own sunlight trait,
		/// at a given point in its day. The trait is what makes the two agree: the same number
		/// that decides whether a solar panel runs decides how hard the ground bakes.
		/// </summary>
		public static WorldEnvironment ForWorld(WorldContainer world, PlanetProfile profile,
			float sunFraction)
		{
			WorldEnvironment e = default(WorldEnvironment);
			float fullSunLux = world != null ? world.sunlight : 0f;
			e.FullSunLux = fullSunLux;
			e.PeakIrradianceWPerM2 = profile.PeakIrradianceWPerM2 > 0f
				? profile.PeakIrradianceWPerM2
				: IrradianceFromLux(fullSunLux);
			e.SolarAbsorptivity = profile.SolarAbsorptivity;
			e.SurfacePressureKPa = profile.SurfacePressureKPa;
			e.BoundaryRate = profile.BoundaryRate;
			e.BoundaryElement = profile.SurfaceElement;
			float ambient = profile.Ambient(sunFraction);
			// TWO ACCUMULATORS, ONE SUM, which is the shape Stationeers already has:
			// `GlobalGasMix.GetGlobalGasMixTemperature` adds both
			// `GetLatentTemperatureOffset()` and `GetExternalInputEnergyOffset()` to its own
			// day curve, and both divide by the same `GetHeatCapacity()`. Ours are separate
			// properties only because they are separately switchable -- the colony's waste
			// heat is a policy question and the planet's own latent heat is physics.
			e.SinkKelvin = ambient + (float)ReservoirRiseKelvin +
				(float)LatentRiseKelvin(SimWorldIndex(world));
			e.BoundaryTemperatureK = e.SinkKelvin;
			return e;
		}

		/// <summary>
		/// The same record for a world with a sun path (<see cref="SunPath"/>): ambient from the sun's
		/// real elevation (<see cref="PlanetProfile.AmbientAtElevation"/>), and the full-sun lux and
		/// irradiance raised to perihelion's.
		///
		/// WHY RAISED. The sim clamps the fraction it forms (lux over <see cref="WorldEnvironment.FullSunLux"/>)
		/// at 1, and a sun path's lux carries the orbit's distance factor, which passes 1 over the
		/// near half of the year. Declaring full sun as the trait times the largest factor the orbit
		/// ever reaches, and scaling the peak flux by the same number, leaves the product -- the flux
		/// that lands -- exactly trait-irradiance times sin(elevation) times the factor, with nothing
		/// clipped at perihelion.
		/// </summary>
		public static WorldEnvironment ForWorld(WorldContainer world, PlanetProfile profile, SunState sun)
		{
			WorldEnvironment e = ForWorld(world, profile, sun.SunFraction);
			float scale = sun.MaxDistanceFactor > 1f ? sun.MaxDistanceFactor : 1f;
			e.FullSunLux *= scale;
			e.PeakIrradianceWPerM2 *= scale;
			float ambient = profile.AmbientAtElevation(sun.ElevationDegrees);
			e.SinkKelvin = ambient + (float)ReservoirRiseKelvin +
				(float)LatentRiseKelvin(SimWorldIndex(world));
			e.BoundaryTemperatureK = e.SinkKelvin;
			return e;
		}

		/// <summary>
		/// The current sun fraction for a world: 0 at night, 1 at noon. Read from the world's own
		/// <c>currentSunlightIntensity</c> against its full-sun trait, which is the same quantity
		/// the sim divides by -- so a caller and the sim never disagree about what time it is.
		/// </summary>
		public static float SunFraction(WorldContainer world)
		{
			if (world == null || world.sunlight <= 0)
			{
				return 0f;
			}
			float f = world.currentSunlightIntensity / world.sunlight;
			return f < 0f ? 0f : (f > 1f ? 1f : f);
		}

		/// <summary>
		/// Pushes one world's environment to the sim, and remembers it so
		/// <see cref="TryGet"/> can answer.
		/// </summary>
		public static void Set(WorldContainer world, WorldEnvironment environment)
		{
			int index = SimWorldIndex(world);
			if (index < 0)
			{
				return;
			}
			Set(index, environment);
		}

		/// <summary>
		/// Pushes one world's environment by sim index. Prefer the
		/// <see cref="WorldContainer"/> overload; this one exists for a caller that already
		/// holds an index, and for the offline case where there is no cluster.
		/// </summary>
		public static void Set(int simWorldIndex, WorldEnvironment environment)
		{
			if (simWorldIndex >= 0)
			{
				byWorld[simWorldIndex] = environment;
			}
			else
			{
				fallback = environment;
				haveFallback = true;
			}
			Push(simWorldIndex, environment);
		}

		/// <summary>
		/// Sets the record every world with none of its own falls back to. A single-asteroid game
		/// wants this and not <see cref="Set(int, WorldEnvironment)"/>: it needs no index and it
		/// cannot be wrong about one.
		/// </summary>
		public static void SetFallback(WorldEnvironment environment)
		{
			Set(-1, environment);
		}

		/// <summary>The record this API last pushed for a world, if any.</summary>
		public static bool TryGet(WorldContainer world, out WorldEnvironment environment)
		{
			return TryGet(SimWorldIndex(world), out environment);
		}

		/// <summary>The record this API last pushed for a sim world index, if any.</summary>
		public static bool TryGet(int simWorldIndex, out WorldEnvironment environment)
		{
			if (simWorldIndex >= 0 && byWorld.TryGetValue(simWorldIndex, out environment))
			{
				return true;
			}
			environment = fallback;
			return haveFallback;
		}

		/// <summary>
		/// Forgets every record. Called on a world unload; a caller re-registering its planets
		/// after a load does not need this.
		/// </summary>
		public static void Clear()
		{
			byWorld.Clear();
			profileByWorldId.Clear();
			lastPushedAmbient.Clear();
			haveFallbackProfile = false;
			fallbackProfile = default(PlanetProfile);
			haveFallback = false;
			fallback = default(WorldEnvironment);
			reservoirKJ = 0.0;
			haveLastRadiated = false;
			latentKJByWorld.Clear();
		}

		// ------------------------------------------------------------------ being a planet

		/// <summary>
		/// Declares that a world IS a planet, and keeps it one.
		///
		/// <see cref="Set(WorldContainer, WorldEnvironment)"/> pushes one record at one instant;
		/// this is the other half, and it is the half a caller actually wants. A planet's sink
		/// and its surface temperature follow its own day, so somebody has to re-evaluate the
		/// profile as the sun moves -- and having every consumer write that loop is exactly the
		/// duplication the framework exists to prevent.
		///
		/// Registration is by <c>WorldContainer.id</c> and survives a cluster whose world list
		/// is rebuilt. It does NOT survive a reload, because nothing here is serialised: a mod
		/// re-registers its planets after a load, the same way it re-registers its elements.
		///
		/// The sweep does not run until <see cref="Install"/> has been called, or unless the
		/// caller drives <see cref="Update"/> itself.
		/// </summary>
		public static void Register(WorldContainer world, PlanetProfile profile)
		{
			if (world == null)
			{
				return;
			}
			profileByWorldId[world.id] = profile;
			lastPushedAmbient.Remove(world.id);
			Update();
		}

		/// <summary>
		/// The profile every world with none of its own gets -- the single-asteroid case, and
		/// the one a rig on a blank canvas wants, because a canvas has exactly one world and no
		/// reason to care which index the cluster gave it.
		/// </summary>
		public static void RegisterFallback(PlanetProfile profile)
		{
			fallbackProfile = profile;
			haveFallbackProfile = true;
			lastPushedAmbient.Remove(int.MinValue);
			Update();
		}

		/// <summary>Stops maintaining a world's environment. The last record pushed stays in the sim.</summary>
		public static void Unregister(WorldContainer world)
		{
			if (world == null)
			{
				return;
			}
			profileByWorldId.Remove(world.id);
			lastPushedAmbient.Remove(world.id);
		}

		/// <summary>The profile a world is registered with, if any.</summary>
		public static bool TryGetProfile(WorldContainer world, out PlanetProfile profile)
		{
			if (world != null && profileByWorldId.TryGetValue(world.id, out profile))
			{
				return true;
			}
			profile = fallbackProfile;
			return haveFallbackProfile;
		}

		/// <summary>True when the world has a profile of its own, not only the fallback.</summary>
		internal static bool HasOwnProfile(WorldContainer world)
		{
			return world != null && profileByWorldId.ContainsKey(world.id);
		}

		/// <summary>
		/// Re-evaluates every registered planet against the current point in its own day and
		/// pushes what moved. Driven by <see cref="Install"/>'s sweep; public so a rig, a test
		/// or a mod with its own schedule can drive it instead.
		///
		/// Sends nothing for a world whose ambient has moved less than
		/// <see cref="MinimumPushKelvin"/> since its last push, so a still world costs a
		/// dictionary lookup and an arithmetic evaluation per tick and no message at all.
		/// </summary>
		public static void Update()
		{
			// The reservoir first, because ForWorld adds its rise to the sink it builds. Returns
			// immediately unless the finite-reservoir policy is switched on.
			AccumulateFromLedger();
			// Every sun path's direction, before the records that read the same sun. Returns at
			// once when no world has one.
			SunPath.Update();

			if (haveFallbackProfile)
			{
				PushProfile(int.MinValue, -1, null, fallbackProfile);
			}
			if (profileByWorldId.Count == 0 || ClusterManager.Instance == null)
			{
				return;
			}
			List<WorldContainer> worlds = ClusterManager.Instance.WorldContainers;
			for (int i = 0; i < worlds.Count; i++)
			{
				WorldContainer world = worlds[i];
				PlanetProfile profile;
				if (world == null || !profileByWorldId.TryGetValue(world.id, out profile))
				{
					continue;
				}
				PushProfile(world.id, i, world, profile);
			}
		}

		private static void PushProfile(int key, int simWorldIndex, WorldContainer world,
			PlanetProfile profile)
		{
			// A world with a sun path takes its temperature from where its own sun is; every other
			// world from the lux vanilla's sine hands it, exactly as before.
			SunState sun;
			WorldEnvironment e = SunPath.TryGetState(world, out sun)
				? ForWorld(world, profile, sun)
				: ForWorld(world, profile, SunFraction(world));
			float last;
			if (lastPushedAmbient.TryGetValue(key, out last) &&
				Mathf.Abs(e.SinkKelvin - last) < MinimumPushKelvin)
			{
				return;
			}
			lastPushedAmbient[key] = e.SinkKelvin;
			Set(simWorldIndex, e);
		}

		/// <summary>
		/// Starts the sweep that keeps registered planets current. One postfix, on the same
		/// 200 ms sim sweep <see cref="Radiation"/> rides.
		///
		/// NOT INSTALLED BY DEFAULT, like every other patch in this assembly -- OniFramework
		/// ships no Harmony patches of its own, so a consumer opts in from its
		/// <c>UserMod2.OnLoad</c>. Idempotent: two mods installing it patch once.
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
			// Declared in the patch table.
			if (!PatchTable.Declare(harmony.Id, typeof(StructureTemperatureComponents), "Sim200ms",
				new Type[] { typeof(float) }, PatchKind.Postfix, typeof(PlanetaryEnvironment), "Sim200msPostfix"))
			{
				throw new InvalidOperationException(
					"PlanetaryEnvironment.Install could not find "
					+ "StructureTemperatureComponents.Sim200ms(float). Without it no registered "
					+ "planet would ever advance through its own day, so this throws rather than "
					+ "leaving a world frozen at the temperature it was registered at.");
			}
			installed = true;
		}

		private static void Sim200msPostfix()
		{
			Update();
		}

		/// <summary>
		/// THE FINITE-RESERVOIR POLICY, and the whole of it. Zero -- the default -- means the
		/// planet is an infinite sink: it has a temperature, that temperature moves with its own
		/// day, and nothing the colony rejects into it accumulates.
		///
		/// Set it to the environment's heat capacity in kJ/K and the colony's waste heat starts
		/// warming the planet: <see cref="ReservoirRiseKelvin"/> becomes the net energy the sim
		/// has charged across the radiative boundary divided by this, and
		/// <see cref="ForWorld"/> adds it to the sink it pushes.
		///
		/// A REAL NUMBER IS ENORMOUS, WHICH IS THE POINT OF MAKING IT A SETTING. Mars' whole
		/// atmosphere is about 2.5e16 kg at roughly 0.8 kJ/(kg K), so a physically honest value
		/// is ~2e16 kJ/K and a colony could run for the heat death of the universe without
		/// moving it a millikelvin. A gameplay value is whatever makes waste heat a problem worth
		/// engineering around, and choosing it is a balancing question that belongs to a live rig
		/// rather than to this file.
		/// </summary>
		public static double ReservoirHeatCapacityKJPerK
		{
			get { return reservoirHeatCapacity; }
			set { reservoirHeatCapacity = value > 0.0 ? value : 0.0; }
		}

		/// <summary>
		/// How much hotter the reservoir is than its own day says, from everything the colony has
		/// put into it. Always zero while <see cref="ReservoirHeatCapacityKJPerK"/> is.
		/// </summary>
		public static double ReservoirRiseKelvin
		{
			get
			{
				return reservoirHeatCapacity > 0.0 ? reservoirKJ / reservoirHeatCapacity : 0.0;
			}
		}

		/// <summary>
		/// The energy the reservoir has accumulated, kJ. Meaningless unless
		/// <see cref="ReservoirHeatCapacityKJPerK"/> is set.
		/// </summary>
		public static double ReservoirEnergyKJ
		{
			get { return reservoirKJ; }
		}

		/// <summary>
		/// Takes the sim's own account of what crossed the radiative boundary since the last call
		/// and adds the net to the reservoir. Call it once per sweep, before
		/// <see cref="ForWorld"/>.
		///
		/// It reads the ledger rather than counting anything itself, which is deliberate: the sim
		/// charges <c>radiated_to_environment</c> at the site where the energy actually left a
		/// building body, and a managed re-derivation would be a second opinion that could differ
		/// from the physics. Absorbed sunlight is NOT subtracted here -- that energy came from
		/// the star, not from the planet, and taking it off the planet's books would let a colony
		/// cool its world by building solar collectors.
		/// </summary>
		public static void AccumulateFromLedger()
		{
			if (reservoirHeatCapacity <= 0.0)
			{
				return;
			}
			EnergyLedgerFacade.Snapshot snapshot;
			if (!EnergyLedgerFacade.TryRead(out snapshot))
			{
				return;
			}
			double radiated = snapshot.RadiatedKJ;
			if (!haveLastRadiated)
			{
				lastRadiatedKJ = radiated;
				haveLastRadiated = true;
				return;
			}
			double delta = radiated - lastRadiatedKJ;
			lastRadiatedKJ = radiated;
			// A ledger that went backwards means a new world, not a planet that cooled itself.
			if (delta > 0.0)
			{
				reservoirKJ += delta;
			}
		}

		[DllImport("SimDLL")]
		private static extern unsafe int SIM_ExtWorldLatentEnergy(int worldIndex,
			double* outJoules);

		/// <summary>
		/// THE PLANETARY THERMOSTAT, and the divisor is the whole of the policy. Zero -- the
		/// default -- means a planet does not notice its own atmosphere changing phase.
		///
		/// Set it to the environment's heat capacity in kJ/K and condensation starts warming the
		/// planet and evaporation starts cooling it: <see cref="LatentRiseKelvin"/> becomes the
		/// signed energy the sim has counted across that world's sky-exposed phase changes
		/// divided by this, and <see cref="ForWorld"/> adds it to the sink it pushes. That is
		/// the negative feedback Stationeers relies on -- condensing warms the planet, and a
		/// warmer planet stops condensing (<c>PlanetaryAtmosphereSimulation.
		/// GetLatentTemperatureOffset</c>, which divides its own <c>LatentEnergyOffset</c> by
		/// the summed heat capacity of four planetary reservoirs).
		///
		/// STATIONEERS' OWN NUMBER FOR MARS IS 1.2699e6 kJ/K, derived
		/// from <c>Mars2.xml</c>'s four gases over
		/// the default 4e10 L global volume. AT THAT DIVISOR THE TERM IS CORRECT AND VERY NEARLY
		/// INERT for a colony-scale grid: an ONI world's whole sky-exposed atmosphere is order
		/// hundreds of kilograms, and moving that planet one kelvin takes about 9.3e4 kg of CO2
		/// condensing. That is not a defect to tune away -- it is what a real planet does, and
		/// it is the reason the reservoirs Mod 4 will add belong in the same sum. A game that
		/// wants waste heat and condensation to be felt sets a smaller number here, exactly as
		/// <see cref="ReservoirHeatCapacityKJPerK"/>'s own remarks describe.
		/// </summary>
		public static double PlanetaryHeatCapacityKJPerK
		{
			get { return planetaryHeatCapacity; }
			set { planetaryHeatCapacity = value > 0.0 ? value : 0.0; }
		}

		/// <summary>
		/// The signed latent energy the sim has counted for one world, kJ, as of the last read.
		/// Positive means its atmosphere has gained energy from condensation.
		///
		/// CUMULATIVE SINCE THE SIM ALLOCATED THAT WORLD and read live from the DLL rather than
		/// integrated here -- the sim charges it at the site the transition happened, and a
		/// managed re-derivation would be a second opinion that could differ from the physics.
		/// Nothing serialises it, so it starts a load at zero the same way the environment
		/// record itself does.
		/// </summary>
		public static double LatentEnergyKJ(int simWorldIndex)
		{
			double kj;
			if (TryReadLatentEnergyKJ(simWorldIndex, out kj))
			{
				return kj;
			}
			return latentKJByWorld.TryGetValue(simWorldIndex, out kj) ? kj : 0.0;
		}

		/// <summary>
		/// How much hotter (or colder) that world's atmosphere is for what has condensed out of
		/// it. Always zero while <see cref="PlanetaryHeatCapacityKJPerK"/> is.
		/// </summary>
		public static double LatentRiseKelvin(int simWorldIndex)
		{
			if (planetaryHeatCapacity <= 0.0 || simWorldIndex < 0)
			{
				return 0.0;
			}
			return LatentEnergyKJ(simWorldIndex) / planetaryHeatCapacity;
		}

		/// <summary>
		/// Reads one world's accumulator straight out of the sim. False on a stock SimDLL, which
		/// is the only reason a caller would prefer this over <see cref="LatentEnergyKJ"/>: it
		/// can tell "no planet has condensed anything" from "there is no custom sim to ask".
		/// </summary>
		public static unsafe bool TryReadLatentEnergyKJ(int simWorldIndex, out double kilojoules)
		{
			kilojoules = 0.0;
			if (simWorldIndex < 0)
			{
				return false;
			}
			try
			{
				double joules = 0.0;
				if (SIM_ExtWorldLatentEnergy(simWorldIndex, &joules) != 1)
				{
					return false;
				}
				kilojoules = joules * 0.001;
				latentKJByWorld[simWorldIndex] = kilojoules;
				return true;
			}
			catch (EntryPointNotFoundException)
			{
				// A stock SimDLL, or a custom one without this export. Warn once and answer zero:
				// a planet with no thermostat is the behaviour every world had before this.
				if (!warnedNoLatent)
				{
					warnedNoLatent = true;
					Debug.LogWarning("[OniFramework] PlanetaryEnvironment: this SimDLL exports no "
						+ "SIM_ExtWorldLatentEnergy, so no planet has a latent thermostat. "
						+ "Needs a custom SimDLL that exports it.");
				}
				return false;
			}
		}

		private static unsafe void Push(int simWorldIndex, WorldEnvironment e)
		{
			int element = -1;
			if (e.BoundaryElement != SimHashes.Void)
			{
				Element resolved = ElementLoader.FindElementByHash(e.BoundaryElement);
				if (resolved != null)
				{
					element = resolved.idx;
				}
			}
			byte[] payload = new byte[36];
			Buffer.BlockCopy(BitConverter.GetBytes(simWorldIndex), 0, payload, 0, 4);
			Buffer.BlockCopy(BitConverter.GetBytes(e.SinkKelvin), 0, payload, 4, 4);
			Buffer.BlockCopy(BitConverter.GetBytes(e.PeakIrradianceWPerM2), 0, payload, 8, 4);
			Buffer.BlockCopy(BitConverter.GetBytes(e.FullSunLux), 0, payload, 12, 4);
			Buffer.BlockCopy(BitConverter.GetBytes(e.SolarAbsorptivity), 0, payload, 16, 4);
			Buffer.BlockCopy(BitConverter.GetBytes(e.SurfacePressureKPa), 0, payload, 20, 4);
			Buffer.BlockCopy(BitConverter.GetBytes(e.BoundaryTemperatureK), 0, payload, 24, 4);
			Buffer.BlockCopy(BitConverter.GetBytes(e.BoundaryRate), 0, payload, 28, 4);
			Buffer.BlockCopy(BitConverter.GetBytes(element), 0, payload, 32, 4);
			try
			{
				fixed (byte* msg = payload)
				{
					global::Sim.SIM_HandleMessage(
						OniExtMessages.SetWorldEnvironment, payload.Length, msg);
				}
			}
			catch (EntryPointNotFoundException)
			{
				// A stock SimDLL. Warn once and carry on: a mod that asks for a planet on a
				// vanilla sim should be told, not crash the load.
				if (!warnedNoSim)
				{
					warnedNoSim = true;
					Debug.LogWarning("[OniFramework] PlanetaryEnvironment: no custom SimDLL, so "
						+ "this world has no environment. Every planetary term is off.");
				}
			}
		}
	}
}
