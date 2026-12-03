using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// A building's config steps as events, per prefab id. Without this hook, up
	/// to 22 flagship patches would be a postfix on one building's <c>CreateBuildingDef</c>,
	/// <c>ConfigureBuildingTemplate</c> or <c>DoPostConfigureComplete</c>. Instead:
	/// <code>
	/// BuildingConfigEvents.For("Electrolyzer").CompleteConfigured += (go, def) => go.AddOrGet&lt;Mine&gt;();
	/// </code>
	///
	/// <b>WHERE.</b> Klei builds every building in one method, <c>BuildingConfigManager.RegisterBuilding</c>,
	/// which calls the three config steps in order through <c>IBuildingConfig</c>. One transpiler there
	/// replaces each of the three calls with a wrapper that makes the same call and then raises the
	/// event. A postfix on <c>RegisterBuilding</c> would be too late: the complete, preview and
	/// under-construction prefabs are cloned from the template between the steps, so an edit to the
	/// template has to land right after <c>ConfigureBuildingTemplate</c>, which is where a postfix on
	/// that method put it. The wrapper still calls the config's own method, so any Harmony patch on it
	/// (a third-party mod's, say) runs as before, and before these events.
	///
	/// The transpiler goes in at the first <see cref="For"/>, so it has to be called before the
	/// buildings load: from the mod's <c>OnLoad</c>.
	///
	/// <b>COPIES.</b> A building registered as a <see cref="PrefabAliases"/> copy raises its base's
	/// events too, base first, then its own, with the copy's own go and def. So <c>For("StorageTile")</c> also
	/// configures every registered copy of the storage tile, as a postfix on the base config's method did. The copy
	/// has to be registered with <see cref="PrefabAliases.Register"/> before the building loads. A handler that must
	/// skip copies checks <c>def.PrefabID</c>.
	/// </summary>
	public static class BuildingConfigEvents
	{
		/// <summary>One building's three events.</summary>
		public sealed class Events
		{
			internal readonly HookList<Action<BuildingDef>> defCreated;
			internal readonly HookList<Action<GameObject, BuildingDef>> templateConfigured;
			internal readonly HookList<Action<GameObject, BuildingDef>> completeConfigured;

			internal Events(string id)
			{
				// Each building's lists share the one transpiler, which is in by the time any of them exists.
				defCreated = new HookList<Action<BuildingDef>>("BuildingConfigEvents[" + id + "].DefCreated", Nothing);
				templateConfigured = new HookList<Action<GameObject, BuildingDef>>(
					"BuildingConfigEvents[" + id + "].TemplateConfigured", Nothing);
				completeConfigured = new HookList<Action<GameObject, BuildingDef>>(
					"BuildingConfigEvents[" + id + "].CompleteConfigured", Nothing);
			}

			/// <summary>After <c>CreateBuildingDef</c>, with the new def, before Klei sets its DLC ids or
			/// builds the template. Where a <c>CreateBuildingDef</c> postfix edited <c>__result</c>.</summary>
			public event Action<BuildingDef> DefCreated
			{
				add { defCreated.Add(value); }
				remove { defCreated.Remove(value); }
			}

			/// <summary>After <c>ConfigureBuildingTemplate</c>, with the template and the def, before the
			/// complete, preview and under-construction prefabs are made from it.</summary>
			public event Action<GameObject, BuildingDef> TemplateConfigured
			{
				add { templateConfigured.Add(value); }
				remove { templateConfigured.Remove(value); }
			}

			/// <summary>After <c>DoPostConfigureComplete</c>, with the complete prefab
			/// (<c>def.BuildingComplete</c>) and the def.</summary>
			public event Action<GameObject, BuildingDef> CompleteConfigured
			{
				add { completeConfigured.Add(value); }
				remove { completeConfigured.Remove(value); }
			}
		}

		private static readonly Dictionary<string, Events> byId = new Dictionary<string, Events>();
		private static bool installed;

		/// <summary>The events of the building with prefab id <paramref name="prefabId"/>. The same object
		/// for the same id. Null for an empty id.</summary>
		public static Events For(string prefabId)
		{
			if (string.IsNullOrEmpty(prefabId))
			{
				FrameworkLog.Warn("BuildingConfigEvents.For needs a prefab id. Ignored.");
				return null;
			}
			Install();
			Events b;
			if (!byId.TryGetValue(prefabId, out b))
			{
				b = new Events(prefabId);
				byId[prefabId] = b;
			}
			return b;
		}

		private static void Nothing(Harmony harmony)
		{
		}

		private static void Install()
		{
			if (installed)
			{
				return;
			}
			installed = true;
			try
			{
				// Declared in the patch table.
				if (!PatchTable.Declare(PatchTable.OwnerOf(typeof(BuildingConfigEvents).Assembly),
					typeof(BuildingConfigManager), "RegisterBuilding", null, PatchKind.Transpiler,
					typeof(BuildingConfigEvents), nameof(RegisterBuildingTranspiler), PatchFlags.Lazy))
				{
					FrameworkLog.Error("BuildingConfigEvents: could not patch BuildingConfigManager.RegisterBuilding, "
						+ "so no building config event will be raised");
				}
			}
			catch (Exception e)
			{
				FrameworkLog.Error("BuildingConfigEvents: could not patch BuildingConfigManager.RegisterBuilding, "
					+ "so no building config event will be raised: " + e);
			}
		}

		// ------------------------------------------------------------------ the transpiler

		private static IEnumerable<CodeInstruction> RegisterBuildingTranspiler(IEnumerable<CodeInstruction> instructions)
		{
			var swaps = new Dictionary<MethodInfo, MethodInfo>
			{
				{ AccessTools.Method(typeof(IBuildingConfig), "CreateBuildingDef"),
					AccessTools.Method(typeof(BuildingConfigEvents), nameof(CreateBuildingDef)) },
				{ AccessTools.Method(typeof(IBuildingConfig), "ConfigureBuildingTemplate"),
					AccessTools.Method(typeof(BuildingConfigEvents), nameof(ConfigureBuildingTemplate)) },
				{ AccessTools.Method(typeof(IBuildingConfig), "DoPostConfigureComplete"),
					AccessTools.Method(typeof(BuildingConfigEvents), nameof(DoPostConfigureComplete)) },
			};
			var done = new HashSet<MethodInfo>();
			foreach (CodeInstruction ins in instructions)
			{
				if ((ins.opcode == OpCodes.Callvirt || ins.opcode == OpCodes.Call) && ins.operand is MethodInfo m
					&& swaps.TryGetValue(m, out MethodInfo wrapper) && done.Add(m))
				{
					// Same stack in (the config, then the method's arguments), same result out.
					var call = new CodeInstruction(OpCodes.Call, wrapper);
					call.labels.AddRange(ins.labels);
					call.blocks.AddRange(ins.blocks);
					yield return call;
					continue;
				}
				yield return ins;
			}
			if (done.Count != swaps.Count)
			{
				FrameworkLog.Error("BuildingConfigEvents: BuildingConfigManager.RegisterBuilding has changed shape; "
					+ done.Count + " of its 3 config calls were found, so some building config events will not be raised.");
			}
		}

		// The events a building raises: its base's first when it is a PrefabAliases copy, then its own.
		// A copy's config wraps its base's, so a postfix on the base config's method runs on the copy too, inside
		// the call; a base's For(...) handler must still reach the copy. Base first keeps that order. Null when the building has no events at all.
		private static Events[] Find(BuildingDef def)
		{
			if (def == null || def.PrefabID == null)
			{
				return null;
			}
			byId.TryGetValue(def.PrefabID, out Events own);
			Events baseEvents = null;
			if (PrefabAliases.TryGetBase(def.PrefabID, out string baseId))
			{
				byId.TryGetValue(baseId, out baseEvents);
			}
			if (baseEvents == null)
			{
				return own == null ? null : new[] { own };
			}
			return own == null ? new[] { baseEvents } : new[] { baseEvents, own };
		}

		private static BuildingDef CreateBuildingDef(IBuildingConfig config)
		{
			BuildingDef def = config.CreateBuildingDef();
			Events[] found = Find(def);
			if (found == null)
			{
				return def;
			}
			foreach (Events b in found)
			{
				foreach (Action<BuildingDef> a in b.defCreated.Handlers)
				{
					try
					{
						a(def);
					}
					catch (Exception e)
					{
						b.defCreated.Fail(a, e);
					}
				}
			}
			return def;
		}

		private static void ConfigureBuildingTemplate(IBuildingConfig config, GameObject go, Tag prefabTag)
		{
			config.ConfigureBuildingTemplate(go, prefabTag);
			Raise(go, b => b.templateConfigured);
		}

		private static void DoPostConfigureComplete(IBuildingConfig config, GameObject go)
		{
			config.DoPostConfigureComplete(go);
			Raise(go, b => b.completeConfigured);
		}

		private static void Raise(GameObject go, Func<Events, HookList<Action<GameObject, BuildingDef>>> pick)
		{
			global::Building building = go != null ? go.GetComponent<global::Building>() : null;
			BuildingDef def = building != null ? building.Def : null;
			Events[] found = Find(def);
			if (found == null)
			{
				return;
			}
			foreach (Events b in found)
			{
				HookList<Action<GameObject, BuildingDef>> hook = pick(b);
				foreach (Action<GameObject, BuildingDef> a in hook.Handlers)
				{
					try
					{
						a(go, def);
					}
					catch (Exception e)
					{
						hook.Fail(a, e);
					}
				}
			}
		}
	}
}
