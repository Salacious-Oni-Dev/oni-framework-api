using System.Collections.Generic;
using HarmonyLib;
using ProcGen;
using ProcGenGame;

namespace OniFramework
{
	/// <summary>
	/// A world with nothing living on it and nothing built on it.
	///
	/// <b>WHY THIS CANNOT BE DONE IN THE WORLD FILE.</b> A world names its subworlds, and the
	/// critters, the plants and the geysers come from inside those: a biome carries spawn tags
	/// like <c>Hatch</c> and <c>PrickleFlower</c>, and a subworld carries its own
	/// <c>subworldTemplateRules</c> full of geysers. Those files are Klei's. A mod reusing
	/// Klei's rust and granite subworlds -- which is the reuse the project asks for -- inherits
	/// their wildlife whether it wants it or not, and the only way to decline is to decline at
	/// the point of spawning.
	///
	/// <b>THE TWO SEAMS.</b> Every critter and every plant a world generates arrives through
	/// <c>MobSpawning.PlaceFeatureAmbientMobs</c> or <c>PlaceBiomeAmbientMobs</c>; every geyser,
	/// vent, ruin and buried artifact arrives through
	/// <c>TemplateSpawning.SpawnTemplatesFromTemplateRules</c>. Each takes the world's settings,
	/// so each can be declined per world. The STARTING template is a different method and is not
	/// touched -- a barren world still lands its colony.
	///
	/// <b>WHAT THIS IS FOR.</b> A planet whose resources come out of its atmosphere and its rock
	/// rather than out of a geyser: the project's "no magic resource sources" rule applied to a
	/// whole world rather than argued geyser by geyser.
	/// </summary>
	public class BarrenWorldRules
	{
		/// <summary>The world this applies to, by file path, e.g. <c>worlds/Mars</c>.</summary>
		public string WorldPath;

		/// <summary>No critters and no plants anywhere on the world.</summary>
		public bool NoWildlife = true;

		/// <summary>
		/// No geysers, vents, ruins, buried artifacts or any other placed template. The starting
		/// base is unaffected: it comes from a different call.
		/// </summary>
		public bool NoTemplates = true;

		/// <summary>
		/// The world's own template rules (<c>worldTemplateRules</c>) that still run when
		/// <see cref="NoTemplates"/> declines the pass: each rule this returns true for is applied,
		/// in the world file's order, and nothing else is. Null keeps none. Subworld rules (the
		/// geysers) are never kept.
		/// </summary>
		public System.Predicate<ProcGen.World.TemplateSpawnRules> KeepTemplateRules;
	}

	/// <summary>The registry of <see cref="BarrenWorldRules"/> and the worldgen patches.</summary>
	public static class BarrenWorlds
	{
		private static readonly Dictionary<string, BarrenWorldRules> byWorld =
			new Dictionary<string, BarrenWorldRules>();
		private static bool installed;

		/// <summary>Declares a world barren. Registering twice replaces.</summary>
		public static bool Register(BarrenWorldRules rules)
		{
			if (rules == null || string.IsNullOrEmpty(rules.WorldPath))
			{
				FrameworkLog.Warn("BarrenWorlds.Register needs rules with a world path. Ignored.");
				return false;
			}
			byWorld[rules.WorldPath] = rules;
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
			// Declared in the patch table.
			PatchTable.Declare(harmony.Id, typeof(MobSpawning), "PlaceFeatureAmbientMobs", null,
				PatchKind.Prefix, typeof(BarrenWorlds), "MobPrefix");
			PatchTable.Declare(harmony.Id, typeof(MobSpawning), "PlaceBiomeAmbientMobs", null,
				PatchKind.Prefix, typeof(BarrenWorlds), "MobPrefix");
			PatchTable.Declare(harmony.Id, typeof(TemplateSpawning), "SpawnTemplatesFromTemplateRules", null,
				PatchKind.Prefix, typeof(BarrenWorlds), "TemplatePrefix");
		}

		private static BarrenWorldRules RulesFor(WorldGenSettings settings)
		{
			if (settings == null || settings.world == null)
			{
				return null;
			}
			BarrenWorldRules rules;
			return byWorld.TryGetValue(settings.world.filePath, out rules) ? rules : null;
		}

		/// <summary>
		/// Returns an empty spawn set rather than letting the pass run. An empty dictionary is
		/// what the caller expects from a cell with nothing suitable in it, so nothing downstream
		/// has to know the difference.
		/// </summary>
		private static bool MobPrefix(WorldGenSettings settings,
			ref Dictionary<int, string> __result)
		{
			BarrenWorldRules rules = RulesFor(settings);
			if (rules == null || !rules.NoWildlife)
			{
				return true;
			}
			__result = new Dictionary<int, string>();
			return false;
		}

		private static bool TemplatePrefix(WorldGenSettings settings, List<TerrainCell> terrainCells,
			SeededRandom myRandom, ref List<TemplateSpawning.TemplateSpawner> templateSpawnTargets,
			ref List<UnityEngine.RectInt> placedPOIBounds)
		{
			BarrenWorldRules rules = RulesFor(settings);
			if (rules == null || !rules.NoTemplates)
			{
				return true;
			}
			if (rules.KeepTemplateRules != null && settings.world.worldTemplateRules != null)
			{
				ApplyKept(rules, settings, terrainCells, myRandom, ref templateSpawnTargets, ref placedPOIBounds);
			}
			return false;
		}

		private static readonly System.Reflection.MethodInfo ApplyTemplateRule =
			AccessTools.Method(typeof(TemplateSpawning), "ApplyTemplateRule");

		/// <summary>The kept rules, through Klei's own <c>TemplateSpawning.ApplyTemplateRule</c>, as
		/// the declined pass would have applied them. A rule that does not fully place is logged,
		/// not thrown: the pass it belongs to was declined, so a worldgen failure here would be ours.</summary>
		private static void ApplyKept(BarrenWorldRules rules, WorldGenSettings settings, List<TerrainCell> terrainCells,
			SeededRandom myRandom, ref List<TemplateSpawning.TemplateSpawner> templateSpawnTargets,
			ref List<UnityEngine.RectInt> placedPOIBounds)
		{
			if (ApplyTemplateRule == null)
			{
				FrameworkLog.Error("barren world: TemplateSpawning.ApplyTemplateRule not found; no kept template rule on "
					+ rules.WorldPath + " was placed.");
				return;
			}
			var usedTemplates = new HashSet<string>();
			var newTargets = new List<TemplateSpawning.TemplateSpawner>();
			foreach (ProcGen.World.TemplateSpawnRules rule in settings.world.worldTemplateRules)
			{
				bool keep;
				try
				{
					keep = rule != null && rules.KeepTemplateRules(rule);
				}
				catch (System.Exception e)
				{
					FrameworkLog.Error("barren world: KeepTemplateRules for " + rules.WorldPath + " threw; rule skipped: " + e);
					continue;
				}
				if (!keep)
				{
					continue;
				}
				object[] args = { settings, terrainCells, myRandom, templateSpawnTargets, placedPOIBounds, rule,
					usedTemplates, null, newTargets };
				bool placed = (bool)ApplyTemplateRule.Invoke(null, args);
				templateSpawnTargets = (List<TemplateSpawning.TemplateSpawner>)args[3];
				placedPOIBounds = (List<UnityEngine.RectInt>)args[4];
				usedTemplates = (HashSet<string>)args[6];
				newTargets = (List<TemplateSpawning.TemplateSpawner>)args[8];
				if (!placed)
				{
					FrameworkLog.Warn("barren world: kept template rule not fully placed on " + rules.WorldPath + ": " + args[7]);
				}
			}
			FrameworkLog.Info("barren world: " + newTargets.Count + " kept template(s) placed on " + rules.WorldPath + ": "
				+ string.Join(", ", new List<string>(usedTemplates).ToArray()));
		}
	}
}
