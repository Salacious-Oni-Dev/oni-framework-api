using System.Collections.Generic;
using HarmonyLib;
using ProcGen;
using Klei;
using ProcGenGame;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// The shape of a planet's surface, and where on it a colony lands.
	///
	/// <b>WHY WORLDGEN CANNOT BE ASKED FOR THIS.</b> ONI's surface is the top edge of a Voronoi
	/// diagram with noise over it: relief is whatever the polygons happened to do. There is no
	/// setting for "mostly flat, with hills every so often", and there is no setting at all for
	/// "the start is on level ground" -- the starting base goes to the CENTROID of the terrain
	/// cell tagged <c>StartLocation</c>, which for any subworld that reaches the sky is a point in
	/// mid-air. A lander on a planet needs both, so both are done here.
	///
	/// <b>WHERE THIS RUNS, AND WHY THAT EXACT POINT.</b> A prefix on
	/// <c>WorldGenSimUtil.DoSettleSim</c>. By then the terrain has been rendered into the cell
	/// array, so there is real ground to reshape; the template spawners exist and carry their
	/// positions, so the lander can be moved onto that ground; and nothing has been stamped or
	/// settled yet, so the settle pass afterwards sees a world that was always this shape. A
	/// postfix anywhere later reshapes a world whose base has already been placed in the old one.
	///
	/// <b>WHAT IT WRITES.</b> For every column: a target ground height, flat at the baseline
	/// except where a hill was rolled; everything above it becomes sky; everything from it down to
	/// the first existing solid becomes rock; and the top few cells become the planet's own
	/// surface material. Backwall is written too -- an unwritten backwall is whatever biome noise
	/// left behind, which is how a Martian plain ends up with an ice wall behind it.
	///
	/// <b>THE LANDING SITE IS RESERVED BEFORE THE HILLS ARE ROLLED</b>, not levelled afterwards,
	/// so the flat ground the lander sits on is continuous with the plain around it rather than a
	/// notch cut into a hillside.
	/// </summary>
	/// <summary>One material the surface can be made of, and how much of the surface it gets.</summary>
	public class SurfaceMaterial
	{
		public SimHashes Element;
		public float Weight = 1f;

		public SurfaceMaterial()
		{
		}

		public SurfaceMaterial(SimHashes element, float weight)
		{
			Element = element;
			Weight = weight;
		}
	}

	public class SurfaceProfile
	{
		/// <summary>The world this shapes, by file path, e.g. <c>worlds/Mars</c>.</summary>
		public string WorldPath;

		/// <summary>
		/// The flat baseline, as a fraction of map height. This is the ground the colony lands on
		/// and the level the plains sit at.
		/// </summary>
		public float GroundLine = 0.78f;

		/// <summary>
		/// The thinnest the surface dressing gets. Zero is meant: a column with no dressing is
		/// bare crust showing through, and it is what stops the dressing reading as a stratum.
		/// </summary>
		public int SurfaceDepthMin;

		/// <summary>The deepest the surface dressing gets.</summary>
		public int SurfaceDepthMax = 6;

		/// <summary>
		/// How many columns a patch of one material runs for before the next is rolled. Small
		/// values make confetti; large ones make stripes of a different kind.
		/// </summary>
		public int PatchWidth = 14;

		/// <summary>
		/// What the surface is made of, weighted. More than one entry is the point: a single
		/// material at a constant depth is a painted band, which is what a planet's surface must
		/// not look like. Empty means no dressing at all -- the crust, flattened.
		/// </summary>
		public List<SurfaceMaterial> Surface = new List<SurfaceMaterial>();

		/// <summary>What fills in under the surface where the old terrain was lower.</summary>
		public SimHashes FillElement = SimHashes.IgneousRock;

		/// <summary>What the sky is. Vacuum is what the planet's own atmosphere then fills.</summary>
		public SimHashes SkyElement = SimHashes.Vacuum;

		/// <summary>Surface temperature for everything this writes, in kelvin.</summary>
		public float Temperature = 214f;

		/// <summary>Cells of flat ground between one hill and the next.</summary>
		public int HillSpacingMin = 40;

		/// <summary>Cells of flat ground between one hill and the next.</summary>
		public int HillSpacingMax = 95;

		/// <summary>How wide a hill is, in cells.</summary>
		public int HillWidthMin = 18;

		/// <summary>How wide a hill is, in cells.</summary>
		public int HillWidthMax = 46;

		/// <summary>How far a hill rises above the baseline, in cells.</summary>
		public int HillHeightMin = 6;

		/// <summary>How far a hill rises above the baseline, in cells.</summary>
		public int HillHeightMax = 30;

		/// <summary>
		/// The width of level ground kept clear for the landing, centred on wherever worldgen
		/// decided the start is. No hill may begin inside it.
		/// </summary>
		public int LandingPlainWidth = 48;

		/// <summary>
		/// Whether the starting base template is moved down onto that ground. Without this the
		/// base stays at the centroid of its terrain cell, which for a surface subworld is a
		/// platform hanging in the sky.
		/// </summary>
		public bool LandOnTheSurface = true;

		/// <summary>Columns left untouched at each edge, where the world border lives.</summary>
		public int EdgeMargin = 3;

		/// <summary>Rows left untouched at the top, where the world border lives.</summary>
		public int TopMargin = 4;
	}

	/// <summary>
	/// The registry of <see cref="SurfaceProfile"/>s and the worldgen patch that applies them.
	/// </summary>
	public static class PlanetSurfaces
	{
		private static readonly Dictionary<string, SurfaceProfile> byWorld =
			new Dictionary<string, SurfaceProfile>();
		private static bool installed;

		/// <summary>Declares the surface shape of a world. Registering twice replaces.</summary>
		public static bool Register(SurfaceProfile profile)
		{
			if (profile == null || string.IsNullOrEmpty(profile.WorldPath))
			{
				FrameworkLog.Warn("PlanetSurfaces.Register needs a profile with a world path."
					+ " Ignored.");
				return false;
			}
			byWorld[profile.WorldPath] = profile;
			return true;
		}

		/// <summary>Patches worldgen. Idempotent.</summary>
		public static void Install(Harmony harmony)
		{
			if (installed || harmony == null)
			{
				return;
			}
			installed = true;
			// Declared in the patch table (the Settling hook's install passes Hooks.Harmony, which collapses into the fw owner).
			PatchTable.Declare(harmony == Hooks.Harmony ? PatchTable.OwnerOf(typeof(PlanetSurfaces).Assembly) : harmony.Id,
				typeof(WorldGenSimUtil), "DoSettleSim", null, PatchKind.Prefix, typeof(PlanetSurfaces), "SettlePrefix",
				PatchFlags.Lazy);
			string owner = harmony == Hooks.Harmony ? PatchTable.OwnerOf(typeof(PlanetSurfaces).Assembly) : harmony.Id;
			PatchTable.Declare(owner, typeof(TemplateSpawning), "SpawnStartingTemplate", null, PatchKind.Prefix,
				typeof(PlanetSurfaces), "StartTemplatePrefix", PatchFlags.Lazy);
			PatchTable.Declare(owner, typeof(TemplateSpawning), "SpawnStartingTemplate", null, PatchKind.Finalizer,
				typeof(PlanetSurfaces), "StartTemplateFinalizer", PatchFlags.Lazy);
		}

		// THE TOP BORDER DOES NOT JUDGE A LANDER THAT LANDS. TemplateSpawning puts the start template at the start
		// cell's centroid and fails the world when it overlaps a world-border strip (the strips WorldGen lays). On a LandOnTheSurface world Carve
		// then keeps that x and replaces the y with the ground's (below), so the centroid's y is never where the lander
		// stands. A world that puts its start high (Mars: 0.80-0.86 of the height) has a start cell that can reach the map
		// top, and then the stale y alone fails the world. So for that one call the top strip is taken out of the
		// list and put back at its own index after; the side and bottom strips still judge the template.
		[System.ThreadStatic] private static List<KeyValuePair<int, RectInt>> stashedTop;

		private static void StartTemplatePrefix(WorldGenSettings settings, ref List<RectInt> placedPOIBounds)
		{
			stashedTop = null;
			if (settings == null || settings.world == null || placedPOIBounds == null)
			{
				return;
			}
			SurfaceProfile profile;
			if (!byWorld.TryGetValue(settings.world.filePath, out profile) || !profile.LandOnTheSurface)
			{
				return;
			}
			int width = settings.world.worldsize.x, height = settings.world.worldsize.y;
			for (int i = placedPOIBounds.Count - 1; i >= 0; i--)
			{
				RectInt r = placedPOIBounds[i];
				if (r.xMin == 0 && r.width == width && r.yMax == height && r.yMin > 0)
				{
					if (stashedTop == null)
					{
						stashedTop = new List<KeyValuePair<int, RectInt>>();
					}
					stashedTop.Add(new KeyValuePair<int, RectInt>(i, r));
					placedPOIBounds.RemoveAt(i);
				}
			}
		}

		private static System.Exception StartTemplateFinalizer(System.Exception __exception, WorldGenSettings settings,
			ref List<RectInt> placedPOIBounds)
		{
			List<KeyValuePair<int, RectInt>> stash = stashedTop;
			stashedTop = null;
			if (stash == null || placedPOIBounds == null)
			{
				return __exception;
			}
			bool added = __exception == null && placedPOIBounds.Count > 0;
			RectInt template = added ? placedPOIBounds[placedPOIBounds.Count - 1] : default(RectInt);
			for (int k = stash.Count - 1; k >= 0; k--)
			{
				int at = Mathf.Min(stash[k].Key, placedPOIBounds.Count);
				placedPOIBounds.Insert(at, stash[k].Value);
				if (added && template.Overlaps(stash[k].Value))
				{
					FrameworkLog.Info("surface: '" + settings.world.filePath + "' start template at the start cell's centroid "
						+ "[" + template.xMin + "," + template.yMin + " " + template.width + "x" + template.height
						+ "] reaches the top border strip [" + stash[k].Value.yMin + ".." + stash[k].Value.yMax
						+ "]; not a failure, the lander is moved down to the ground when the surface is carved.");
				}
			}
			return __exception;
		}

		/// <summary>The handler type of <see cref="Settling"/>.</summary>
		public delegate void SettlingHandler(WorldGenSettings settings, ref WorldgenSimData simData, int baseId);

		private static readonly HookList<SettlingHandler> settling = new HookList<SettlingHandler>(
			"PlanetSurfaces.Settling", Install);

		/// <summary>
		/// Before <c>WorldGenSimUtil.DoSettleSim</c> settles any world (registered or not), after a
		/// registered profile has carved its surface: the cells the settle starts from, and the
		/// world's base id. Mods use this event instead of patching the same method themselves.
		/// </summary>
		public static event SettlingHandler Settling
		{
			add { settling.Add(value); }
			remove { settling.Remove(value); }
		}

		private static void SettlePrefix(WorldGenSettings settings, ref WorldgenSimData simData,
			Data data, List<TemplateSpawning.TemplateSpawner> templateSpawnTargets, int baseId)
		{
			Carve(settings, ref simData, data, templateSpawnTargets);
			foreach (SettlingHandler h in settling.Handlers)
			{
				try
				{
					h(settings, ref simData, baseId);
				}
				catch (System.Exception e)
				{
					settling.Fail(h, e);
				}
			}
		}

		private static void Carve(WorldGenSettings settings, ref WorldgenSimData simData,
			Data data, List<TemplateSpawning.TemplateSpawner> templateSpawnTargets)
		{
			if (settings == null || settings.world == null || simData.cells == null)
			{
				return;
			}
			SurfaceProfile profile;
			if (!byWorld.TryGetValue(settings.world.filePath, out profile))
			{
				return;
			}

			int width = settings.world.worldsize.x;
			int height = settings.world.worldsize.y;
			if (width <= 0 || height <= 0 || simData.cells.Length < width * height)
			{
				FrameworkLog.Warn("surface: '" + profile.WorldPath + "' is " + width + "x" + height
					+ " but the cell array holds " + simData.cells.Length + "; left alone.");
				return;
			}

			TemplateSpawning.TemplateSpawner start = FindStartSpawner(settings, templateSpawnTargets);
			int landingX = (start != null) ? start.position.x : width / 2;

			int seed = (data != null) ? data.globalTerrainSeed : 0;
			int[] ground = BuildProfile(profile, seed, width, height, landingX);
			Carve(profile, ref simData, width, height, ground, seed);

			if (start != null && profile.LandOnTheSurface)
			{
				// The template's own lowest row goes on the first cell above the ground, so a
				// template whose bottom row is its floor lands standing on the plain.
				int lowest = (int)start.container.info.min.y;
				int groundTop = ground[Mathf.Clamp(landingX, 0, width - 1)];
				start.position = new Vector2I(start.position.x, groundTop + 1 - lowest);

				// AND THE BASE START POSITION GOES WITH IT, which is not optional and is not
				// cosmetic. `WorldGen` sets it to the start NODE's centroid, and that one point
				// decides three things: the eighteen-cell circle `WorldGenSpawner.DoReveal`
				// uncovers, and therefore which cells are Spawnable, and therefore whether the
				// template's own buildings are instantiated at load or left waiting for somebody
				// to reveal them; where `NewBaseScreen` points the camera; and, through the
				// printing pod that did or did not spawn, whether any duplicants arrive at all.
				// Moving the lander without moving this leaves a colony that generates perfectly
				// and is empty.
				if (data != null && data.gameSpawnData != null)
				{
					data.gameSpawnData.baseStartPos = new Vector2I(landingX, groundTop + 1);
				}

				FrameworkLog.Info("surface: '" + profile.WorldPath + "' landing site at x="
					+ landingX + ", ground y=" + groundTop + "; start template moved to y="
					+ start.position.y + " and the base start position with it.");
			}
		}

		/// <summary>
		/// The spawner carrying the world's starting base template. Matched by the template's own
		/// name rather than by position, because position is the thing about to be changed.
		/// </summary>
		private static TemplateSpawning.TemplateSpawner FindStartSpawner(WorldGenSettings settings,
			List<TemplateSpawning.TemplateSpawner> spawners)
		{
			string wanted = settings.world.startingBaseTemplate;
			if (spawners == null || string.IsNullOrEmpty(wanted))
			{
				return null;
			}
			for (int i = 0; i < spawners.Count; i++)
			{
				if (spawners[i] != null && spawners[i].container != null
					&& spawners[i].container.name == wanted)
				{
					return spawners[i];
				}
			}
			FrameworkLog.Warn("surface: no spawner carries starting template '" + wanted
				+ "', so the base was not moved onto the ground.");
			return null;
		}

		/// <summary>
		/// The ground height of every column: the baseline, with raised-cosine hills rolled along
		/// it, and a clear plain around the landing site.
		///
		/// Seeded from the world's own terrain seed, so the same world regenerates the same hills.
		/// </summary>
		private static int[] BuildProfile(SurfaceProfile profile, int seed, int width, int height,
			int landingX)
		{
			int baseline = Mathf.Clamp(Mathf.RoundToInt(height * profile.GroundLine),
				profile.SurfaceDepthMax + 2, height - profile.TopMargin - profile.HillHeightMax - 2);
			int[] ground = new int[width];
			for (int x = 0; x < width; x++)
			{
				ground[x] = baseline;
			}

			KRandom random = new KRandom(seed ^ 0x5A17E);
			int plainLeft = landingX - profile.LandingPlainWidth / 2;
			int plainRight = landingX + profile.LandingPlainWidth / 2;

			int cursor = random.Next(profile.HillSpacingMin, profile.HillSpacingMax + 1);
			while (cursor < width)
			{
				int hillWidth = random.Next(profile.HillWidthMin, profile.HillWidthMax + 1);
				int hillHeight = random.Next(profile.HillHeightMin, profile.HillHeightMax + 1);
				int left = cursor;
				int right = cursor + hillWidth;

				// The landing plain is reserved, not levelled afterwards: a hill that would reach
				// into it is skipped whole, so the plain runs on into the ground either side.
				bool clearsThePlain = right < plainLeft || left > plainRight;
				if (clearsThePlain)
				{
					for (int x = left; x < right && x < width; x++)
					{
						if (x < 0)
						{
							continue;
						}
						float t = (float)(x - left) / hillWidth;
						float rise = 0.5f * (1f - Mathf.Cos(t * 2f * Mathf.PI));
						ground[x] = baseline + Mathf.RoundToInt(rise * hillHeight);
					}
				}
				cursor = right + random.Next(profile.HillSpacingMin, profile.HillSpacingMax + 1);
			}
			return ground;
		}

		/// <summary>
		/// Writes the profile into the cells: sky above the line, the planet's own material at it,
		/// rock filling in beneath until the old terrain takes over.
		///
		/// <b>THE DRESSING VARIES ON PURPOSE, IN TWO WAYS AT ONCE.</b> A constant depth of one
		/// material over flat ground is a painted band -- it is the first thing that gives away
		/// that a surface was written rather than grown. So the depth is a smooth field that
		/// reaches zero (bare crust showing through), it thins further wherever the ground is
		/// climbing, and which material a column gets is a second smooth field, so materials
		/// arrive in patches rather than per-cell confetti.
		/// </summary>
		private static void Carve(SurfaceProfile profile, ref WorldgenSimData simData, int width,
			int height, int[] ground, int seed)
		{
			Element sky = ElementLoader.FindElementByHash(profile.SkyElement);
			Element fill = ElementLoader.FindElementByHash(profile.FillElement);
			if (sky == null || fill == null)
			{
				FrameworkLog.Warn("surface: '" + profile.WorldPath + "' names an element that does"
					+ " not exist, so its surface was left alone.");
				return;
			}
			Element[] dressing = ResolveSurface(profile);
			float fillMass = Mathf.Max(fill.defaultValues.mass, 100f);
			int ceiling = height - profile.TopMargin;

			float[] depthField = SmoothField(seed ^ 0x0D3B7, width, Mathf.Max(profile.PatchWidth, 2));
			float[] patchField = SmoothField(seed ^ 0x7A1C5, width, Mathf.Max(profile.PatchWidth, 2));

			for (int x = profile.EdgeMargin; x < width - profile.EdgeMargin; x++)
			{
				int top = Mathf.Clamp(ground[x], profile.SurfaceDepthMax + 1, ceiling - 1);

				// Everything above the ground line is sky. The planet's own atmosphere fills it
				// once the world is running; worldgen only has to stop putting rock there.
				for (int y = top + 1; y < ceiling; y++)
				{
					int cell = y * width + x;
					simData.cells[cell].SetValues(sky.idx, profile.Temperature, 0f);
					simData.backwallCells[cell].SetValues(sky.idx, 0f, 0f);
				}

				int depth = Mathf.RoundToInt(Mathf.Lerp(profile.SurfaceDepthMin,
					profile.SurfaceDepthMax, depthField[x]));
				depth -= SlopeAt(ground, x, width);
				depth = Mathf.Clamp(depth, 0, profile.SurfaceDepthMax);
				Element dressed = (dressing.Length > 0)
					? dressing[Mathf.Clamp((int)(patchField[x] * dressing.Length), 0,
						dressing.Length - 1)]
					: null;

				// The dressing, where there is any.
				if (dressed != null)
				{
					float mass = Mathf.Max(dressed.defaultValues.mass, 100f);
					for (int y = top; y > top - depth && y >= 0; y--)
					{
						int cell = y * width + x;
						simData.cells[cell].SetValues(dressed.idx, profile.Temperature, mass);
						simData.backwallCells[cell].SetValues(fill.idx, fillMass,
							profile.Temperature);
					}
				}

				// Under it, rock down to wherever the old terrain already is solid. A column whose
				// old surface was below the new line gets filled; one that was above it was
				// already cut away by the sky pass.
				for (int y = top - depth; y >= 0; y--)
				{
					int cell = y * width + x;
					Element here = ElementLoader.elements[simData.cells[cell].elementIdx];
					if (here != null && here.IsSolid && y < top - depth)
					{
						break;
					}
					simData.cells[cell].SetValues(fill.idx, profile.Temperature, fillMass);
					simData.backwallCells[cell].SetValues(fill.idx, fillMass, profile.Temperature);
				}
			}
			FrameworkLog.Info("surface: '" + profile.WorldPath + "' shaped "
				+ (width - 2 * profile.EdgeMargin) + " columns to a "
				+ Mathf.RoundToInt(height * profile.GroundLine) + "-cell ground line, dressed in "
				+ dressing.Length + " material(s).");
		}

		/// <summary>
		/// The declared materials expanded into a weighted bag, so picking one is an index rather
		/// than a walk. Anything that does not name a real element is dropped with a warning
		/// rather than silently becoming vacuum.
		/// </summary>
		private static Element[] ResolveSurface(SurfaceProfile profile)
		{
			List<Element> bag = new List<Element>();
			if (profile.Surface == null)
			{
				return bag.ToArray();
			}
			for (int i = 0; i < profile.Surface.Count; i++)
			{
				SurfaceMaterial material = profile.Surface[i];
				if (material == null || material.Weight <= 0f)
				{
					continue;
				}
				Element element = ElementLoader.FindElementByHash(material.Element);
				if (element == null)
				{
					FrameworkLog.Warn("surface: '" + profile.WorldPath + "' names a surface"
						+ " material that does not exist; skipped.");
					continue;
				}
				int slots = Mathf.Max(1, Mathf.RoundToInt(material.Weight));
				for (int slot = 0; slot < slots; slot++)
				{
					bag.Add(element);
				}
			}
			return bag.ToArray();
		}

		/// <summary>
		/// How hard the ground is climbing or falling at a column, in cells. Used to thin the
		/// dressing on a slope, because loose material does not sit on a hillside the way it sits
		/// on a plain.
		/// </summary>
		private static int SlopeAt(int[] ground, int x, int width)
		{
			int left = ground[Mathf.Max(x - 1, 0)];
			int right = ground[Mathf.Min(x + 1, width - 1)];
			return Mathf.Abs(right - left);
		}

		/// <summary>
		/// A smooth 0..1 field across the map: random values every <paramref name="period"/>
		/// columns, smoothstepped between. Enough to make patches read as patches; not worth a
		/// real noise implementation when the output is a handful of cells deep.
		/// </summary>
		private static float[] SmoothField(int seed, int width, int period)
		{
			KRandom random = new KRandom(seed);
			int stops = width / period + 2;
			float[] anchors = new float[stops];
			for (int i = 0; i < stops; i++)
			{
				anchors[i] = (float)random.NextDouble();
			}
			float[] field = new float[width];
			for (int x = 0; x < width; x++)
			{
				int index = x / period;
				float t = (float)(x % period) / period;
				t = t * t * (3f - 2f * t);
				field[x] = Mathf.Lerp(anchors[index], anchors[index + 1], t);
			}
			return field;
		}
	}
}
