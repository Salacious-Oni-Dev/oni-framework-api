using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace OniFramework
{
	/// <summary>
	/// Which mod owns the behaviour of a vanilla building, when more than one mod rewrites it.
	///
	/// WHY THIS EXISTS. Two mods that each postfix the same building config both apply, in
	/// mod-list order, and nothing tells either that the other is there. The first case was the
	/// Hydrogen Generator: Mod 2 gives it one mixed gas inlet and adds the water after each burn,
	/// Rephysicalized gives it a room O2 intake and a fixed 0.1 H2 + 0.8 O2 -> 0.9 water formula,
	/// and with both on the building made its water twice (Mod 2 owns it, the other side yields).
	/// Patch priority cannot settle
	/// that -- both postfixes still run -- and a hard dependency between unrelated mods is worse
	/// than the clash. A claim is the smallest shared fact that lets the yielding side step aside.
	///
	/// HOW IT IS USED. The owning mod calls <see cref="Claim"/> from its <c>OnLoad</c>, before any
	/// building config runs, passing its own static id (the Harmony id the game gives the mod).
	///
	/// THE CLAIM IS ENFORCED IN ONE PLACE. The first claim
	/// installs one prefix on <c>BuildingConfigManager.RegisterBuilding</c>, the method every
	/// building config passes through exactly once: after every mod's <c>OnLoad</c>, before any
	/// of the config's own methods have run. For a claimed building it removes, from every method
	/// the config type itself declares (<c>CreateBuildingDef</c>, <c>ConfigureBuildingTemplate</c>,
	/// <c>DoPostConfigureComplete</c>, the preview and under-construction hooks, <c>ConfigurePost</c>),
	/// each patch whose Harmony id is neither the owner's nor one the owner allowed
	/// (<see cref="Allow"/>). A removed patch therefore never runs. Every removal is logged with the
	/// building, the owner, the removed patch's Harmony id and method, and kept in
	/// <see cref="Removed"/>. Ownership is judged by Harmony id because that is how the game
	/// itself attributes a patch to a mod (<c>KMod.DLLLoader.LoadDLLs</c>:
	/// <c>Harmony.GetPatchInfo(method).Owners.Contains(harmonyId)</c>, harmonyId = the mod's static id).
	///
	/// WHAT ENFORCEMENT CANNOT REACH, by construction: a patch on a SHARED method that branches on
	/// the building inside its body (an <c>IBuildingConfig</c> base method, <c>EnergyGenerator</c>,
	/// <c>BuildingTemplates</c>, a <c>LoadGeneratedBuildings</c> postfix editing the def afterwards),
	/// behaviour attached by component type, data edits (tuning, strings, recipes), a patch added
	/// after the building registered, and a config that has no <c>ID</c> constant (logged, not
	/// enforced). Removing a shared-method patch would strip it from every other building, so those
	/// stay with the yielding mod: it can check <see cref="IsClaimed"/> (or <see cref="OwnerOf"/>)
	/// itself and return early.
	///
	/// A mod that must load without this framework reads the claim by reflection;
	/// <see cref="OwnerOf"/> exists for that, since it takes one string and returns one:
	/// <code>
	/// var t = HarmonyLib.AccessTools.TypeByName("OniFramework.BuildingClaims");
	/// var ownerOf = t == null ? null : HarmonyLib.AccessTools.Method(t, "OwnerOf");
	/// bool claimed = ownerOf != null &amp;&amp; ownerOf.Invoke(null, new object[] { "HydrogenGenerator" }) != null;
	/// </code>
	///
	/// FIRST CLAIM WINS, and a second claimant is refused with an error naming both mods, rather
	/// than the later one silently taking over: which mod owns a building should never depend on
	/// the order of the mod list, and a refusal is the one outcome both authors will see.
	/// </summary>
	public static class BuildingClaims
	{
		/// <summary>One patch that enforcement took off a claimed building's config.</summary>
		public sealed class Removal
		{
			/// <summary>The claimed building's id.</summary>
			public readonly string PrefabId;
			/// <summary>The owning mod's static id.</summary>
			public readonly string ClaimedBy;
			/// <summary>The Harmony id of the patch that was removed.</summary>
			public readonly string HarmonyId;
			/// <summary>The patched config method, as <c>Type.Method</c>.</summary>
			public readonly string Method;
			/// <summary>The removed patch method, as <c>Type.Method</c>.</summary>
			public readonly string Patch;
			/// <summary>prefix, postfix, transpiler or finalizer.</summary>
			public readonly string Kind;

			internal Removal(string prefabId, string claimedBy, string harmonyId, string method, string patch, string kind)
			{
				PrefabId = prefabId;
				ClaimedBy = claimedBy;
				HarmonyId = harmonyId;
				Method = method;
				Patch = patch;
				Kind = kind;
			}

			/// <summary>The same line the log carries.</summary>
			public override string ToString()
			{
				return "removed " + Kind + " " + Patch + " (Harmony id '" + HarmonyId + "') from " + Method
					+ ": " + PrefabId + " is claimed by " + ClaimedBy;
			}
		}

		private sealed class Entry
		{
			internal string Owner;
			internal string Reason;
			internal readonly HashSet<string> Allowed = new HashSet<string>();
		}

		private const string EnforcerHarmonyId = "OniFramework.BuildingClaims";

		private static readonly Dictionary<string, Entry> claims = new Dictionary<string, Entry>();
		private static readonly List<Removal> removed = new List<Removal>();
		private static readonly Dictionary<Type, string> idOfConfig = new Dictionary<Type, string>();
		private static readonly HashSet<Type> enforced = new HashSet<Type>();
		private static bool enforcerInstalled;

		/// <summary>
		/// Claims <paramref name="prefabId"/> (a building id such as
		/// <c>HydrogenGeneratorConfig.ID</c>) for <paramref name="ownerModId"/>, the claiming mod's
		/// static id, which is also the Harmony id its patches carry. <paramref name="reason"/> is
		/// logged and shown to anyone who reads the claim.
		///
		/// Returns true when the claim is held by <paramref name="ownerModId"/> afterwards,
		/// including when the same mod claims twice. Returns false, and logs an error naming both
		/// mods, when another mod claimed it first.
		/// </summary>
		public static bool Claim(string prefabId, string ownerModId, string reason)
		{
			if (string.IsNullOrEmpty(prefabId) || string.IsNullOrEmpty(ownerModId))
			{
				FrameworkLog.Error("BuildingClaims: a claim needs a building id and an owner (got '"
					+ prefabId + "', '" + ownerModId + "')");
				return false;
			}

			Entry held;
			if (claims.TryGetValue(prefabId, out held))
			{
				if (held.Owner == ownerModId)
				{
					return true;
				}
				FrameworkLog.Error("BuildingClaims: " + ownerModId + " tried to claim " + prefabId
					+ ", already claimed by " + held.Owner + " (" + held.Reason + "); the first claim stands");
				return false;
			}

			claims[prefabId] = new Entry { Owner = ownerModId, Reason = reason ?? string.Empty };
			FrameworkLog.Info("BuildingClaims: " + prefabId + " claimed by " + ownerModId
				+ (string.IsNullOrEmpty(reason) ? string.Empty : " (" + reason + ")"));
			if (AlreadyRegistered(prefabId))
			{
				FrameworkLog.Error("BuildingClaims: " + prefabId + " was claimed by " + ownerModId
					+ " after the building registered; other mods' patches on it already ran and are not removed."
					+ " Claim from OnLoad.");
			}
			InstallEnforcer();
			return true;
		}

		/// <summary>
		/// Lets the patches carrying <paramref name="harmonyId"/> stay on a building
		/// <paramref name="ownerModId"/> claimed. Only the owner can allow. Returns false, with a
		/// warning, when the building is unclaimed or claimed by another mod.
		/// </summary>
		public static bool Allow(string prefabId, string ownerModId, string harmonyId)
		{
			Entry held;
			if (prefabId == null || !claims.TryGetValue(prefabId, out held) || held.Owner != ownerModId)
			{
				FrameworkLog.Warn("BuildingClaims: " + ownerModId + " tried to allow '" + harmonyId + "' on "
					+ prefabId + ", which it does not own");
				return false;
			}
			if (!string.IsNullOrEmpty(harmonyId) && held.Allowed.Add(harmonyId))
			{
				FrameworkLog.Info("BuildingClaims: " + ownerModId + " allows '" + harmonyId + "' to patch " + prefabId);
			}
			return true;
		}

		/// <summary>True when some mod has claimed <paramref name="prefabId"/>; names it.</summary>
		public static bool IsClaimed(string prefabId, out string ownerModId)
		{
			Entry held;
			if (prefabId != null && claims.TryGetValue(prefabId, out held))
			{
				ownerModId = held.Owner;
				return true;
			}
			ownerModId = null;
			return false;
		}

		/// <summary>
		/// The claiming mod's id, or null when <paramref name="prefabId"/> is unclaimed. The
		/// reflection-friendly form of <see cref="IsClaimed"/>.
		/// </summary>
		public static string OwnerOf(string prefabId)
		{
			string owner;
			return IsClaimed(prefabId, out owner) ? owner : null;
		}

		/// <summary>The reason the owner gave, or null when unclaimed.</summary>
		public static string ReasonFor(string prefabId)
		{
			Entry held;
			return prefabId != null && claims.TryGetValue(prefabId, out held) ? held.Reason : null;
		}

		/// <summary>Every claim, building id to owning mod id. A snapshot; later claims do not appear in it.</summary>
		public static IDictionary<string, string> All
		{
			get
			{
				var copy = new Dictionary<string, string>(claims.Count);
				foreach (KeyValuePair<string, Entry> pair in claims)
				{
					copy[pair.Key] = pair.Value.Owner;
				}
				return copy;
			}
		}

		/// <summary>Every patch enforcement removed so far, in order. A snapshot.</summary>
		public static IList<Removal> Removed
		{
			get { return removed.ToArray(); }
		}

		// ------------------------------------------------------------------ enforcement
		//
		// Installed by hand on the first claim, never by attribute: OniFramework patches nothing
		// merely by being loaded, and an attributed class would be swept up by a consumer's
		// Harmony.PatchAll(assembly).

		private static void InstallEnforcer()
		{
			if (enforcerInstalled)
			{
				return;
			}
			enforcerInstalled = true;
			// Declared in the patch table under
			// EnforcerHarmonyId, which stays the owner (the enforcer skips its own patches by it).
			if (!PatchTable.Declare(EnforcerHarmonyId, typeof(BuildingConfigManager), "RegisterBuilding",
				new[] { typeof(IBuildingConfig) }, PatchKind.Prefix, typeof(BuildingClaims), nameof(RegisterBuildingPrefix),
				PatchFlags.Enforcer))
			{
				FrameworkLog.Error("BuildingClaims: BuildingConfigManager.RegisterBuilding(IBuildingConfig) could not be patched;"
					+ " claims are recorded but not enforced");
			}
		}

		private static void RegisterBuildingPrefix(IBuildingConfig config)
		{
			if (config == null || claims.Count == 0)
			{
				return;
			}
			Type type = config.GetType();
			if (enforced.Contains(type))
			{
				return;
			}
			string prefabId = IdOf(type);
			Entry entry;
			if (prefabId == null || !claims.TryGetValue(prefabId, out entry))
			{
				return;
			}
			enforced.Add(type);
			try
			{
				Enforce(type, prefabId, entry);
			}
			catch (Exception e)
			{
				FrameworkLog.Error("BuildingClaims: enforcing the claim on " + prefabId + " failed: " + e);
			}
		}

		private static void Enforce(Type configType, string prefabId, Entry entry)
		{
			const BindingFlags declared = BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic
				| BindingFlags.Instance | BindingFlags.Static;
			int count = 0;
			foreach (MethodInfo method in configType.GetMethods(declared))
			{
				HarmonyLib.Patches info = Harmony.GetPatchInfo(method);
				if (info == null)
				{
					continue;
				}
				var foreign = new List<KeyValuePair<HarmonyLib.Patch, string>>();
				Collect(info.Prefixes, "prefix", entry, foreign);
				Collect(info.Postfixes, "postfix", entry, foreign);
				Collect(info.Transpilers, "transpiler", entry, foreign);
				Collect(info.Finalizers, "finalizer", entry, foreign);
				foreach (KeyValuePair<HarmonyLib.Patch, string> pair in foreign)
				{
					HarmonyLib.Patch patch = pair.Key;
					new Harmony(patch.owner).Unpatch(method, patch.PatchMethod);
					var removal = new Removal(prefabId, entry.Owner, patch.owner, Name(method), Name(patch.PatchMethod), pair.Value);
					removed.Add(removal);
					count++;
					FrameworkLog.Warn("BuildingClaims: " + removal
						+ (string.IsNullOrEmpty(entry.Reason) ? string.Empty : " (" + entry.Reason + ")"));
				}
			}
			FrameworkLog.Info("BuildingClaims: " + prefabId + " (" + configType.Name + ") enforced for "
				+ entry.Owner + ", " + count + " patch(es) of other mods removed");
		}

		private static void Collect(IEnumerable<HarmonyLib.Patch> patches, string kind, Entry entry,
			List<KeyValuePair<HarmonyLib.Patch, string>> into)
		{
			if (patches == null)
			{
				return;
			}
			foreach (HarmonyLib.Patch patch in patches)
			{
				if (patch.owner != entry.Owner && patch.owner != EnforcerHarmonyId && !entry.Allowed.Contains(patch.owner))
				{
					into.Add(new KeyValuePair<HarmonyLib.Patch, string>(patch, kind));
				}
			}
		}

		// The building id a config registers under, read from its ID constant before
		// CreateBuildingDef runs (Klei's configs all carry `public const string ID`).
		private static string IdOf(Type configType)
		{
			string id;
			if (idOfConfig.TryGetValue(configType, out id))
			{
				return id;
			}
			id = null;
			FieldInfo field = configType.GetField("ID", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
			if (field != null && field.FieldType == typeof(string))
			{
				id = field.IsLiteral ? field.GetRawConstantValue() as string : field.GetValue(null) as string;
			}
			idOfConfig[configType] = id;
			if (id == null)
			{
				foreach (KeyValuePair<string, Entry> pair in claims)
				{
					if (configType.Name == pair.Key + "Config")
					{
						FrameworkLog.Error("BuildingClaims: " + configType.FullName + " has no ID constant, so the claim on "
							+ pair.Key + " cannot be enforced");
					}
				}
			}
			return id;
		}

		private static bool AlreadyRegistered(string prefabId)
		{
			List<BuildingDef> defs = Assets.BuildingDefs;
			if (defs == null)
			{
				return false;
			}
			foreach (BuildingDef def in defs)
			{
				if (def != null && def.PrefabID == prefabId)
				{
					return true;
				}
			}
			return false;
		}

		private static string Name(MethodBase method)
		{
			return method == null ? "?" : (method.DeclaringType != null ? method.DeclaringType.FullName + "." : string.Empty) + method.Name;
		}
	}
}
