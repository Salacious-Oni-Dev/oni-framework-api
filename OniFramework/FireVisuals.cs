using System;
using System.Collections.Generic;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// WHAT A FIRE LOOKS LIKE. (The smoke system came from an idea by Kaz.) Vanilla ONI has no fire;
	/// this draws one at every cell <see cref="Fires"/> says is burning:
	/// <list type="bullet">
	/// <item>a FLAME BODY, shader <c>OniFramework/Flame</c>: one quad per visible fire, every fire in
	/// one mesh, one draw call. Sized by <see cref="FireState.Intensity"/>, coloured by
	/// <see cref="FireLook"/>, and it writes ONI's emissive buffer so the game's own bloom makes it
	/// glow;</item>
	/// <item>SPARKS, and SMOKE PUFFS from a sooty fire, from ONE shared ParticleSystem (shader
	/// <c>OniFramework/Spark</c>), Stationeers' <c>AtmosphericFire</c> arrangement: a 5000-particle
	/// cap, each fire emitting at its own position, every fire thinned as the system fills.</item>
	/// </list>
	///
	/// Opt-in (<see cref="Enable"/>), and lights are separate (<see cref="FireLights"/>). Only fires
	/// inside the camera's view are drawn or emit, and with no fires nothing is built or drawn.
	///
	/// EMISSION IS PER SECOND, NOT PER FRAME. Stationeers emits a fire's 1-5 particles every frame;
	/// ONI's frame rate is unbounded (a rig has run at 840 fps), so a per-frame count would mean a
	/// different fire on every machine. Rates below are per second of scaled game time, so a paused
	/// game emits nothing and its particles hold still.
	///
	/// It adds CRACKLE, bursts of falling embers
	/// on a Poisson clock per fire; a fire's spark rate rising with <see cref="Ignition.Combustibility"/>
	/// of the air around it; and a SPARK BURST for every <see cref="Ignition.Spark"/>, bigger,
	/// brighter and longer-lived the more combustible the air at the spark. "The more combustible,
	/// the more it sparkles, then it combusts" is the same numbers seen twice: past ignition the
	/// cells themselves burn and draw as fires.
	///
	/// Purely visual: it reads <see cref="Fires"/> and <see cref="Ignition"/>, writes nothing back,
	/// and its jitter comes from its own <c>System.Random</c>, never a sim or <c>KRandom</c> stream.
	/// </summary>
	public static class FireVisuals
	{
		/// <summary>Flame width, cells, at the smallest and at a full-size fire.</summary>
		public static float FlameWidthSmall = 0.55f, FlameWidthFull = 1.25f;

		/// <summary>Flame height, cells, at the smallest and at a full-size fire.</summary>
		public static float FlameHeightSmall = 0.7f, FlameHeightFull = 2.2f;

		/// <summary>Side of the square a gas fire is drawn in, cells, at the smallest and at a
		/// full-size fire. Larger than a cell so burning neighbours overlap into one body.</summary>
		public static float AirFlameSizeSmall = 1.1f, AirFlameSizeFull = 1.9f;

		/// <summary>Sparks per second at the smallest and at a full-size fire.</summary>
		public static float SparksPerSecondSmall = 3f, SparksPerSecondFull = 26f;

		/// <summary>Smoke puffs per second from a full-size, fully starved fire (scaled by size and
		/// by the smoke share below). Default 10.</summary>
		public static float SmokePerSecondFull = 55f;

		/// <summary>What share of the full smoke rate a PERFECTLY CLEAN fire still shows, 0..1.
		/// Default 0.35.
		///
		/// A fire has to look like a fire. Until this existed the plume was
		/// driven by soot alone, so a campfire with enough oxygen -- which is most campfires --
		/// burned completely clean, emitted not one puff, and read on screen as a flame with
		/// nothing coming off it. This is VISUAL ONLY: it changes no soot, no mass and no heat,
		/// and the sim's own particulate is still exactly what the burn produced.</summary>
		public static float SmokeCleanShare = 0.75f;

		/// <summary>The smallest share of the full smoke rate any lit fire shows, whatever its
		/// size, 0..1. Default 0.4.
		///
		/// The plume used to scale LINEARLY with intensity, and intensity is the burn rate measured
		/// against a full flame of 0.025 kg/s. A campfire ticking over at a hundredth of that
		/// scored about 0.04 and so emitted a puff every few seconds: not a thin plume, no plume.
		/// The rate now follows the SQUARE ROOT of intensity and cannot fall below this, so a small
		/// fire still smokes and a big one still smokes more.</summary>
		public static float SmokeMinScale = 0.4f;

		/// <summary>How many cells above a fire the smoke is checked for a ceiling. Default 14.
		/// Beyond this it is treated as open sky, since a puff's own lifetime ends it first.</summary>
		public static int SmokeMaxRiseCells = 14;

		/// <summary>What share of the puffs stopped by a ceiling are replaced by one rolling along
		/// it, 0..1. Default 0.7.</summary>
		public static float SmokeRollShare = 0.7f;

		/// <summary>The shared particle system's cap. Stationeers' <c>MAXFireParticles</c>.</summary>
		public const int MaxParticles = 5000;

		/// <summary>
		/// CRACKLE: bursts of embers per second from a full-size fire, on a
		/// random (Poisson) clock, scaled by the fire's size. Default 1.6. Embers fly out and fall
		/// under gravity, from their own small particle system.
		/// </summary>
		public static float CrackleBurstsPerSecondFull = 1.6f;

		/// <summary>Embers in one crackle burst, at the smallest and a full-size fire.</summary>
		public static int CrackleEmbersSmall = 3, CrackleEmbersFull = 8;

		/// <summary>
		/// How much a combustible atmosphere multiplies a fire's spark rate: rate x (1 + this x
		/// <see cref="Ignition.Combustibility"/>). Default 2. "The more combustible the air, the more
		/// it sparkles".
		/// </summary>
		public static float CombustibilitySparkBoost = 2f;

		/// <summary>Sparks in the burst drawn for one <see cref="Ignition.Spark"/>, at combustibility
		/// 0 and 1.</summary>
		public static int SparkBurstSmall = 4, SparkBurstFull = 24;

		/// <summary>Life of those sparks, seconds, at combustibility 0 and 1.</summary>
		public static float SparkBurstLifeSmall = 0.15f, SparkBurstLifeFull = 0.6f;

		/// <summary>The embers' particle cap.</summary>
		public const int MaxEmbers = 1500;

		private const int MaxQueuedBursts = 256;
		internal static readonly List<KeyValuePair<int, float>> queuedBursts =
			new List<KeyValuePair<int, float>>();

		private static bool enabled;
		private static FireRenderer renderer;
		private static bool shadersFailed;

		/// <summary>Whether <see cref="Enable"/> has run.</summary>
		public static bool Enabled
		{
			get { return enabled; }
		}

		/// <summary>Fires drawn last frame.</summary>
		public static int DrawnLastFrame { get; internal set; }

		/// <summary>Live particles in the shared system.</summary>
		public static int ParticleCount
		{
			get { return renderer != null ? renderer.ParticleCount : 0; }
		}

		/// <summary>
		/// Start drawing fires. Needs <see cref="Combustion.Install"/>, and the framework's shader
		/// bundle beside OniFramework.dll (<see cref="ShaderBundles.FrameworkBundle"/>); without the
		/// bundle it logs once and draws nothing, and <see cref="FireLights"/> still work.
		/// Idempotent; call from a mod's OnLoad.
		/// </summary>
		public static void Enable()
		{
			if (enabled)
			{
				return;
			}
			SimExtFrame.Bound += EnsureRenderer;
			Ignition.Sparked += OnSparked;
			enabled = true;
		}

		// A spark is drawn where it happened, as a burst sized by how combustible the air is there.
		// Queued to the renderer's next frame; a sparker firing with no renderer yet just drops.
		private static void OnSparked(int cell, float combustibility)
		{
			if (renderer == null || queuedBursts.Count >= MaxQueuedBursts)
			{
				return;
			}
			queuedBursts.Add(new KeyValuePair<int, float>(cell, combustibility));
		}

		// Once per sim tick: a running world without a renderer gets one. The renderer's GameObject
		// lives in the game scene, so a load destroys it and the next tick makes a new one.
		private static void EnsureRenderer()
		{
			if (renderer != null || shadersFailed || Game.Instance == null)
			{
				return;
			}
			Shader flame = ShaderBundles.LoadFramework("OniFramework/Flame");
			Shader spark = ShaderBundles.LoadFramework("OniFramework/Spark");
			if (flame == null || spark == null)
			{
				shadersFailed = true;
				FrameworkLog.Warn("FireVisuals: the fire shaders did not load (see the ShaderBundles "
					+ "line above); fires will not be drawn until the game restarts. Lights are unaffected.");
				return;
			}
			// Optional: an older bundle has no AirFlame, and gas fires then draw
			// with the floor flame.
			Shader airFlame = ShaderBundles.LoadFramework("OniFramework/AirFlame");
			var go = new GameObject("OniFramework.FireVisuals");
			renderer = go.AddComponent<FireRenderer>();
			renderer.Init(flame, spark, airFlame);
		}

		internal static void Forget(FireRenderer r)
		{
			if (ReferenceEquals(renderer, r))
			{
				renderer = null;
			}
		}
	}

	/// <summary>The per-world drawing half of <see cref="FireVisuals"/>. Not for direct use.</summary>
	public sealed class FireRenderer : MonoBehaviour
	{
		// One batch per flame look: floor fires (OniFramework/Flame) and gas burning in the air
		// (OniFramework/AirFlame). Each is one mesh and one draw call.
		private sealed class QuadBatch
		{
			internal Material Material;
			internal Mesh Mesh;
			internal readonly List<Vector3> Verts = new List<Vector3>();
			internal readonly List<Vector2> Uv0 = new List<Vector2>();
			internal readonly List<Vector2> Uv1 = new List<Vector2>();
			internal readonly List<Color> Colors = new List<Color>();
			internal readonly List<int> Tris = new List<int>();

			internal QuadBatch(Shader shader, int queue, string name)
			{
				Material = new Material(shader) { renderQueue = queue };
				Mesh = new Mesh { name = name };
				Mesh.MarkDynamic();
			}

			internal int Quads
			{
				get { return Verts.Count / 4; }
			}

			internal void Clear()
			{
				Verts.Clear();
				Uv0.Clear();
				Uv1.Clear();
				Colors.Clear();
				Tris.Clear();
			}

			internal void Add(float x0, float y0, float x1, float y1, float z, Vector2 data, Color c)
			{
				int v = Verts.Count;
				Verts.Add(new Vector3(x0, y0, z));
				Verts.Add(new Vector3(x1, y0, z));
				Verts.Add(new Vector3(x1, y1, z));
				Verts.Add(new Vector3(x0, y1, z));
				Uv0.Add(new Vector2(0f, 0f));
				Uv0.Add(new Vector2(1f, 0f));
				Uv0.Add(new Vector2(1f, 1f));
				Uv0.Add(new Vector2(0f, 1f));
				for (int k = 0; k < 4; k++)
				{
					Uv1.Add(data);
					Colors.Add(c);
				}
				Tris.Add(v);
				Tris.Add(v + 2);
				Tris.Add(v + 1);
				Tris.Add(v);
				Tris.Add(v + 3);
				Tris.Add(v + 2);
			}

			internal void Draw()
			{
				if (Verts.Count == 0)
				{
					return;
				}
				Mesh.Clear();
				Mesh.SetVertices(Verts);
				Mesh.SetUVs(0, Uv0);
				Mesh.SetUVs(1, Uv1);
				Mesh.SetColors(Colors);
				Mesh.SetTriangles(Tris, 0);
				Mesh.RecalculateBounds();
				Graphics.DrawMesh(Mesh, Matrix4x4.identity, Material, 0, null, 0, null, false, false);
			}

			internal void Destroy()
			{
				if (Mesh != null)
				{
					UnityEngine.Object.Destroy(Mesh);
				}
				if (Material != null)
				{
					UnityEngine.Object.Destroy(Material);
				}
			}
		}

		private QuadBatch floorFlames;
		private QuadBatch airFlames;
		private ParticleSystem particles;
		private ParticleSystem embers;
		private readonly List<FireState> fires = new List<FireState>();
		private readonly Dictionary<int, float> sparkCarry = new Dictionary<int, float>();
		private readonly Dictionary<int, float> smokeCarry = new Dictionary<int, float>();
		// Seconds until each fire's next crackle; Poisson, so exponential gaps.
		private readonly Dictionary<int, float> crackleWait = new Dictionary<int, float>();
		// Each fire's combustibility, refreshed at most every CombustibilityRefreshSeconds.
		private readonly Dictionary<int, float> combustibility = new Dictionary<int, float>();
		private float combustibilityAge = float.MaxValue;
		private const float CombustibilityRefreshSeconds = 0.2f;
		private readonly HashSet<int> seen = new HashSet<int>();
		private readonly List<int> stale = new List<int>();
		private readonly System.Random rng = new System.Random(0x0F12E);

		internal int ParticleCount
		{
			get { return particles != null ? particles.particleCount : 0; }
		}

		internal void Init(Shader flame, Shader spark, Shader airFlame)
		{
			floorFlames = new QuadBatch(flame, 3501, "OniFramework.Flames");
			// Without the air shader (an older bundle), gas fires fall back to the floor flame.
			airFlames = airFlame != null ? new QuadBatch(airFlame, 3501, "OniFramework.AirFlames")
				: null;

			var pgo = new GameObject("OniFramework.FireParticles");
			pgo.transform.SetParent(transform, false);
			particles = pgo.AddComponent<ParticleSystem>();
			particles.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
			ParticleSystem.MainModule main = particles.main;
			main.playOnAwake = false;
			main.loop = true;
			main.maxParticles = FireVisuals.MaxParticles;
			main.simulationSpace = ParticleSystemSimulationSpace.World;
			main.gravityModifier = 0f;
			ParticleSystem.EmissionModule emission = particles.emission;
			emission.enabled = false;
			ParticleSystem.ShapeModule shape = particles.shape;
			shape.enabled = false;
			ParticleSystem.ColorOverLifetimeModule fade = particles.colorOverLifetime;
			fade.enabled = true;
			// The array properties, not SetKeys: Unity 6 overloads SetKeys with ReadOnlySpan, which
			// a net48 build cannot resolve (CS1705 against netstandard 2.1).
			var g = new Gradient();
			g.colorKeys = new[] { new GradientColorKey(Color.white, 0f),
				new GradientColorKey(Color.white, 1f) };
			g.alphaKeys = new[] { new GradientAlphaKey(1f, 0f), new GradientAlphaKey(0.8f, 0.4f),
				new GradientAlphaKey(0f, 1f) };
			fade.color = new ParticleSystem.MinMaxGradient(g);
			ParticleSystemRenderer pr = pgo.GetComponent<ParticleSystemRenderer>();
			pr.material = new Material(spark) { renderQueue = 3502 };
			pr.renderMode = ParticleSystemRenderMode.Billboard;
			particles.Play();

			// Embers fall, sparks and smoke do not: gravity is per system, so the crackle has its
			// own. A cell is one world unit, so 0.35 is about 3.4 cells/s^2 -- an ember arcs over
			// a cell or two, not a stone's drop.
			var ego = new GameObject("OniFramework.FireEmbers");
			ego.transform.SetParent(transform, false);
			embers = ego.AddComponent<ParticleSystem>();
			embers.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
			ParticleSystem.MainModule em = embers.main;
			em.playOnAwake = false;
			em.loop = true;
			em.maxParticles = FireVisuals.MaxEmbers;
			em.simulationSpace = ParticleSystemSimulationSpace.World;
			em.gravityModifier = 0.35f;
			ParticleSystem.EmissionModule ee = embers.emission;
			ee.enabled = false;
			ParticleSystem.ShapeModule es = embers.shape;
			es.enabled = false;
			ParticleSystem.ColorOverLifetimeModule efade = embers.colorOverLifetime;
			efade.enabled = true;
			var eg = new Gradient();
			eg.colorKeys = new[] { new GradientColorKey(Color.white, 0f),
				new GradientColorKey(new Color(1f, 0.45f, 0.15f), 1f) };
			eg.alphaKeys = new[] { new GradientAlphaKey(1f, 0f), new GradientAlphaKey(0.9f, 0.6f),
				new GradientAlphaKey(0f, 1f) };
			efade.color = new ParticleSystem.MinMaxGradient(eg);
			ParticleSystemRenderer er = ego.GetComponent<ParticleSystemRenderer>();
			er.material = pr.material;
			er.renderMode = ParticleSystemRenderMode.Billboard;
			embers.Play();
		}

		private void OnDestroy()
		{
			FireVisuals.Forget(this);
			if (floorFlames != null)
			{
				floorFlames.Destroy();
			}
			if (airFlames != null)
			{
				airFlames.Destroy();
			}
		}

		private void LateUpdate()
		{
			Camera cam = Camera.main;
			Rect view = cam != null && cam.orthographic
				? ViewRect(cam, 3f)
				: new Rect(float.MinValue / 2f, float.MinValue / 2f, float.MaxValue, float.MaxValue);
			float z = Grid.GetLayerZ(Grid.SceneLayer.FXFront);
			float dt = Time.deltaTime;
			DrainSparkBursts(view, z);

			fires.Clear();
			Fires.GetActive(fires);
			FireVisuals.DrawnLastFrame = 0;
			if (fires.Count == 0)
			{
				sparkCarry.Clear();
				smokeCarry.Clear();
				crackleWait.Clear();
				combustibility.Clear();
				return;
			}
			combustibilityAge += dt;
			bool refresh = combustibilityAge >= CombustibilityRefreshSeconds;
			if (refresh)
			{
				combustibilityAge = 0f;
			}
			float load = particles != null ? (float)particles.particleCount / FireVisuals.MaxParticles : 1f;
			// Stationeers thins every fire as the system fills: lerp(5, 1, count / max) emitters.
			float thin = Mathf.Lerp(1f, 0.2f, Mathf.Clamp01(load));

			floorFlames.Clear();
			if (airFlames != null)
			{
				airFlames.Clear();
			}
			seen.Clear();

			for (int i = 0; i < fires.Count; i++)
			{
				FireState f = fires[i];
				Vector3 baseCentre = Grid.CellToPosCBC(f.Cell, Grid.SceneLayer.FXFront);
				if (!view.Contains(new Vector2(baseCentre.x, baseCentre.y)))
				{
					continue;
				}
				seen.Add(f.Cell);
				Color c = FireLook.FlameColor(f);
				if (f.InAir && airFlames != null)
				{
					AddAirFlame(f, z, c);
				}
				else
				{
					AddFlame(baseCentre, z, f, c);
				}
				if (particles != null && dt > 0f)
				{
					float comb;
					if (refresh || !combustibility.TryGetValue(f.Cell, out comb))
					{
						comb = Ignition.Combustibility(f.Cell);
						combustibility[f.Cell] = comb;
					}
					Emit(f, baseCentre, z, c, dt, thin, comb);
					// Crackle is solid fuel popping; burning gas does not crackle.
					if (!f.InAir)
					{
						Crackle(f, baseCentre, z, c, dt, thin);
					}
				}
			}
			FireVisuals.DrawnLastFrame = floorFlames.Quads + (airFlames != null ? airFlames.Quads : 0);

			stale.Clear();
			foreach (int cell in sparkCarry.Keys)
			{
				if (!seen.Contains(cell))
				{
					stale.Add(cell);
				}
			}
			for (int i = 0; i < stale.Count; i++)
			{
				sparkCarry.Remove(stale[i]);
				smokeCarry.Remove(stale[i]);
				crackleWait.Remove(stale[i]);
				combustibility.Remove(stale[i]);
			}

			floorFlames.Draw();
			if (airFlames != null)
			{
				airFlames.Draw();
			}
		}

		// Gas burning in the air: a quad centred on the cell and larger than it, so burning
		// neighbours overlap into one body of flame. Sized by intensity like the floor flame.
		private void AddAirFlame(FireState f, float z, Color c)
		{
			Vector3 centre = Grid.CellToPosCCC(f.Cell, Grid.SceneLayer.FXFront);
			float size = Mathf.Lerp(FireVisuals.AirFlameSizeSmall, FireVisuals.AirFlameSizeFull,
				f.Intensity);
			c.a = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(f.Intensity / 0.15f));
			float seed = Mathf.Repeat(f.Cell * 0.618034f, 1f);
			float half = size * 0.5f;
			airFlames.Add(centre.x - half, centre.y - half, centre.x + half, centre.y + half, z,
				new Vector2(seed, f.CleanBurn), c);
		}

		private void AddFlame(Vector3 baseCentre, float z, FireState f, Color c)
		{
			float w = Mathf.Lerp(FireVisuals.FlameWidthSmall, FireVisuals.FlameWidthFull, f.Intensity);
			float h = Mathf.Lerp(FireVisuals.FlameHeightSmall, FireVisuals.FlameHeightFull, f.Intensity);
			// A dying fire fades instead of shrinking to a speck.
			c.a = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(f.Intensity / 0.15f));
			float seed = Mathf.Repeat(f.Cell * 0.618034f, 1f);
			var data = new Vector2(seed, f.CleanBurn);
			floorFlames.Add(baseCentre.x - w * 0.5f, baseCentre.y - 0.1f, baseCentre.x + w * 0.5f,
				baseCentre.y - 0.1f + h, z, data, c);
		}

		private void Emit(FireState f, Vector3 baseCentre, float z, Color c, float dt, float thin,
			float comb)
		{
			float sparkRate = Mathf.Lerp(FireVisuals.SparksPerSecondSmall,
				FireVisuals.SparksPerSecondFull, f.Intensity) * thin
				* (1f + FireVisuals.CombustibilitySparkBoost * comb);
			float carry;
			sparkCarry.TryGetValue(f.Cell, out carry);
			carry += sparkRate * dt;
			int n = (int)carry;
			sparkCarry[f.Cell] = carry - n;
			float h = Mathf.Lerp(FireVisuals.FlameHeightSmall, FireVisuals.FlameHeightFull, f.Intensity);
			for (int i = 0; i < n; i++)
			{
				var p = new ParticleSystem.EmitParams
				{
					position = new Vector3(baseCentre.x + Range(-0.3f, 0.3f), baseCentre.y + h * Range(0.2f, 0.7f), z - 0.01f),
					velocity = new Vector3(Range(-0.35f, 0.35f), Range(1.0f, 2.4f) * (0.6f + f.Intensity), 0f),
					startColor = Color.Lerp(c, new Color(1f, 0.95f, 0.75f, 1f), Range(0f, 0.5f)),
					startSize = Range(0.05f, 0.11f),
					startLifetime = Range(0.35f, 0.9f),
				};
				particles.Emit(p, 1);
			}

			// A clean burn keeps its floor and a sooty one adds to it, so the dirtiest fire still
			// smokes hardest and no fire smokes not at all. See SmokeCleanShare for the why.
			float soot = Mathf.Clamp01(1f - f.CleanBurn);
			float share = Mathf.Clamp01(FireVisuals.SmokeCleanShare
				+ soot * (1f - Mathf.Clamp01(FireVisuals.SmokeCleanShare)));
			if (share <= 0.02f)
			{
				return;
			}
			float scale = Mathf.Max(Mathf.Clamp01(FireVisuals.SmokeMinScale),
				Mathf.Sqrt(Mathf.Clamp01(f.Intensity)));
			float smokeRate = FireVisuals.SmokePerSecondFull * share * scale * thin;
			smokeCarry.TryGetValue(f.Cell, out carry);
			carry += smokeRate * dt;
			n = (int)carry;
			smokeCarry[f.Cell] = carry - n;
			// HOW FAR UP THE SMOKE CAN ACTUALLY GO. The particle system knows nothing about the
			// grid, so a puff given a rising velocity and a fixed lifetime sails straight through
			// rock -- smoke pouring out through the ceiling of a sealed pocket.
			// Counted once per cell per tick, not per puff: a fire does not move, and this is a
			// handful of Grid.Solid reads either way.
			int headroom = 0;
			int above = f.Cell;
			while (headroom < FireVisuals.SmokeMaxRiseCells)
			{
				above = Grid.CellAbove(above);
				if (!Grid.IsValidCell(above) || Grid.Solid[above])
				{
					break;
				}
				headroom++;
			}

			// AND HOW FAR IT CAN ROLL once it is up there. Smoke that stopped at a ceiling and then
			// ran sideways went straight out through the side walls of a sealed pocket
			// -- the roof was solved and the walls were not. Counted along the ceiling
			// row, once per cell per tick, the same way.
			int ceilCell = f.Cell;
            for (int up = 0; up < headroom; up++)
			{
				ceilCell = Grid.CellAbove(ceilCell);
			}
			int leftRoom = 0, rightRoom = 0;
			int probe = ceilCell;
			while (leftRoom < FireVisuals.SmokeMaxRiseCells)
			{
				probe = Grid.CellLeft(probe);
				if (!Grid.IsValidCell(probe) || Grid.Solid[probe]) { break; }
				leftRoom++;
			}
			probe = ceilCell;
			while (rightRoom < FireVisuals.SmokeMaxRiseCells)
			{
				probe = Grid.CellRight(probe);
				if (!Grid.IsValidCell(probe) || Grid.Solid[probe]) { break; }
				rightRoom++;
			}

			for (int i = 0; i < n; i++)
			{
				// Lighter, bigger and far less transparent than it was. Two things eat a puff's
				// opacity before it reaches the screen: the system's colorOverLifetime gradient
				// fades every particle to nothing over its life, and the SPARK material these
				// share draws a soft radial dot, so only a puff's middle ever shows the alpha
				// asked for. Dark grey at 0.35 alpha through both was smoke you had to be told
				// was there. Rate is high enough that puffs overlap, which is
				// what actually reads as a plume rather than as particles.
				float grey = Range(0.11f, 0.24f);
				// The climb, cut off at whatever is overhead. headroom is in cells and a cell is
				// one world unit, so the time to the ceiling is simply distance over speed.
				float rise = Range(0.55f, 1.2f);
				// WHERE THE CEILING ACTUALLY IS. headroom counts the open cells ABOVE the fire's
				// own cell, and that cell is a full unit tall itself, so the underside overhead
				// sits at baseCentre.y + 1 + headroom. Measuring from baseCentre alone put the
				// turn one whole tile low, so smoke went to the sides one tile early.
				float spawnY = baseCentre.y + h * Range(0.7f, 1.0f);
				float ceilingY = baseCentre.y + 1f + headroom;
				float free = Range(2.4f, 4.2f);
				float toCeiling = rise > 0.01f
					? Mathf.Max(0f, (ceilingY - 0.2f) - spawnY) / rise
					: free;
				bool capped = toCeiling < free;
				float life = Mathf.Max(0.35f, capped ? toCeiling : free);
				var p = new ParticleSystem.EmitParams
				{
					position = new Vector3(baseCentre.x + Range(-0.2f, 0.2f), spawnY, z - 0.005f),
					velocity = new Vector3(Range(-0.2f, 0.2f), rise, 0f),
					startColor = new Color(grey, grey * 0.95f, grey * 0.9f, Range(0.85f, 1.0f)),
					startSize = Range(0.7f, 1.5f),
					startLifetime = life,
				};
				particles.Emit(p, 1);

				// AND THEN IT ROLLS. A puff whose climb was cut short by a ceiling is replaced at
				// that ceiling by one travelling sideways, which is what smoke meeting a roof
				// actually does: it spreads along the underside and plumes out from there. Only
				// when the ceiling is what stopped it -- smoke with open sky above just rises.
				if (!capped || Range(0f, 1f) > FireVisuals.SmokeRollShare)
				{
					continue;
				}
				// Rolls toward whichever side has room, and dies at the wall on that side.
				float dir = (leftRoom <= 0 && rightRoom <= 0) ? 0f
					: leftRoom <= 0 ? 1f
					: rightRoom <= 0 ? -1f
					: (Range(0f, 1f) < 0.5f ? -1f : 1f);
				if (dir == 0f)
				{
					continue;
				}
				float room = Mathf.Max(0f, (dir < 0f ? leftRoom : rightRoom) - 0.25f);
				float speed = Range(0.5f, 1.4f);
				float rollLife = Mathf.Max(0.3f, Mathf.Min(Range(2.0f, 3.6f), room / speed));
				var roll = new ParticleSystem.EmitParams
				{
					position = new Vector3(baseCentre.x + Range(-0.3f, 0.3f),
						ceilingY - Range(0.2f, 0.5f), z - 0.005f),
					velocity = new Vector3(dir * speed, Range(-0.05f, 0.15f), 0f),
					startColor = new Color(grey, grey * 0.95f, grey * 0.9f, Range(0.7f, 0.95f)),
					startSize = Range(0.8f, 1.7f),
					startLifetime = rollLife,
				};
				particles.Emit(roll, 1);
			}
		}

		// Poisson crackle: the gap to a fire's next burst is exponential with mean 1 / rate, so
		// bursts come irregularly the way a real fire pops, not on a metronome.
		private void Crackle(FireState f, Vector3 baseCentre, float z, Color c, float dt, float thin)
		{
			float rate = FireVisuals.CrackleBurstsPerSecondFull * f.Intensity * thin;
			if (!(rate > 0f) || embers == null)
			{
				return;
			}
			float wait;
			if (!crackleWait.TryGetValue(f.Cell, out wait))
			{
				wait = NextGap(rate);
			}
			wait -= dt;
			while (wait <= 0f)
			{
				int n = Mathf.RoundToInt(Mathf.Lerp(FireVisuals.CrackleEmbersSmall,
					FireVisuals.CrackleEmbersFull, f.Intensity) * Range(0.7f, 1.3f));
				float h = Mathf.Lerp(FireVisuals.FlameHeightSmall, FireVisuals.FlameHeightFull,
					f.Intensity);
				for (int i = 0; i < n; i++)
				{
					// Radial, biased up: an angle within 70 degrees of vertical.
					float a = Range(-1.22f, 1.22f);
					float speed = Range(1.5f, 3.5f) * (0.7f + 0.6f * f.Intensity);
					var p = new ParticleSystem.EmitParams
					{
						position = new Vector3(baseCentre.x + Range(-0.2f, 0.2f),
							baseCentre.y + h * Range(0.1f, 0.4f), z - 0.012f),
						velocity = new Vector3(Mathf.Sin(a) * speed, Mathf.Cos(a) * speed, 0f),
						startColor = Color.Lerp(new Color(1f, 0.9f, 0.6f, 1f), c, Range(0f, 0.3f)),
						startSize = Range(0.04f, 0.08f),
						startLifetime = Range(0.5f, 1.1f),
					};
					embers.Emit(p, 1);
				}
				wait += NextGap(rate);
			}
			crackleWait[f.Cell] = wait;
		}

		private float NextGap(float rate)
		{
			double u = rng.NextDouble();
			return (float)(-Math.Log(1.0 - u) / rate);
		}

		// One burst per Ignition.Spark: more, brighter and longer-lived sparks the more combustible
		// the air at the spark is, so a sparker in a leaking room visibly works up to the flash.
		private void DrainSparkBursts(Rect view, float z)
		{
			List<KeyValuePair<int, float>> q = FireVisuals.queuedBursts;
			if (q.Count == 0)
			{
				return;
			}
			if (particles == null || Time.deltaTime <= 0f)
			{
				q.Clear();
				return;
			}
			for (int b = 0; b < q.Count; b++)
			{
				int cell = q[b].Key;
				float comb = Mathf.Clamp01(q[b].Value);
				if (!Grid.IsValidCell(cell))
				{
					continue;
				}
				Vector3 centre = Grid.CellToPosCCC(cell, Grid.SceneLayer.FXFront);
				if (!view.Contains(new Vector2(centre.x, centre.y)))
				{
					continue;
				}
				int n = Mathf.RoundToInt(Mathf.Lerp(FireVisuals.SparkBurstSmall,
					FireVisuals.SparkBurstFull, comb));
				float life = Mathf.Lerp(FireVisuals.SparkBurstLifeSmall,
					FireVisuals.SparkBurstLifeFull, comb);
				Color hot = Color.Lerp(new Color(1f, 0.85f, 0.45f, 1f), new Color(0.75f, 0.9f, 1f, 1f),
					comb * 0.6f);
				for (int i = 0; i < n; i++)
				{
					float a = Range(0f, 6.2831853f);
					float speed = Range(0.8f, 2.6f) * (1f + comb);
					var p = new ParticleSystem.EmitParams
					{
						position = new Vector3(centre.x + Range(-0.15f, 0.15f),
							centre.y + Range(-0.15f, 0.15f), z - 0.015f),
						velocity = new Vector3(Mathf.Cos(a) * speed, Mathf.Sin(a) * speed, 0f),
						startColor = hot,
						startSize = Range(0.03f, 0.07f) * (1f + 0.5f * comb),
						startLifetime = life * Range(0.6f, 1.2f),
					};
					particles.Emit(p, 1);
				}
			}
			q.Clear();
		}

		private float Range(float a, float b)
		{
			return a + (float)rng.NextDouble() * (b - a);
		}

		private static Rect ViewRect(Camera cam, float margin)
		{
			float h = cam.orthographicSize;
			float w = h * cam.aspect;
			Vector3 p = cam.transform.position;
			return new Rect(p.x - w - margin, p.y - h - margin, 2f * (w + margin), 2f * (h + margin));
		}
	}
}
