using System;
using System.Collections.Generic;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// Settings of a building that a template cannot carry, set by name from any mod.
	///
	/// <c>TemplateLoader.PlaceBuilding</c> applies only a building's amounts and three fixed
	/// numeric <c>other_values</c> keys (joulesAvailable, sealedDoorDirection, switchSetting), and
	/// a building's links to other buildings are instance ids that do not exist until the stamp
	/// mints them. So a cabin that comes with a programmed chip is set up in code after the stamp
	/// (see <see cref="LandedRocketSpec.InteriorReady"/>). This registry lets that code live in the
	/// mod that owns the cabin without referencing the mod that owns the building: the building's
	/// mod declares its settings here, and any mod applies them by prefab id and key.
	///
	/// Every prefab has the built-in text key <c>"name"</c>, which goes to the vanilla
	/// <c>UserNameable.SetName</c>.
	/// </summary>
	public static class BuildingSettings
	{
		/// <summary>The built-in key every prefab with a <c>UserNameable</c> answers.</summary>
		public const string NameKey = "name";

		private static readonly Dictionary<string, Func<GameObject, string, bool>> texts =
			new Dictionary<string, Func<GameObject, string, bool>>();
		private static readonly Dictionary<string, Func<GameObject, GameObject, bool>> links =
			new Dictionary<string, Func<GameObject, GameObject, bool>>();

		/// <summary>
		/// Declares a text setting of a prefab. Called by the mod that owns the building; the
		/// function returns false when it refuses the value. Registering a key twice replaces it.
		/// </summary>
		public static void Register(string prefabId, string key, Func<GameObject, string, bool> apply)
		{
			if (string.IsNullOrEmpty(prefabId) || string.IsNullOrEmpty(key) || apply == null)
			{
				FrameworkLog.Warn("BuildingSettings.Register: prefab id, key and function are all required");
				return;
			}
			texts[prefabId + "\n" + key] = apply;
		}

		/// <summary>
		/// Declares a setting of a prefab that names another building (a chip's socket, say).
		/// Called by the mod that owns the building; the function returns false when it refuses
		/// the target. Registering a key twice replaces it.
		/// </summary>
		public static void RegisterLink(string prefabId, string key, Func<GameObject, GameObject, bool> apply)
		{
			if (string.IsNullOrEmpty(prefabId) || string.IsNullOrEmpty(key) || apply == null)
			{
				FrameworkLog.Warn("BuildingSettings.RegisterLink: prefab id, key and function are all required");
				return;
			}
			links[prefabId + "\n" + key] = apply;
		}

		/// <summary>
		/// Sets a text setting on a building. False, with one warning in the log, when the
		/// building is null, nobody declared the key for its prefab, or the owner refused the
		/// value. Never throws.
		/// </summary>
		public static bool Apply(GameObject building, string key, string value)
		{
			string prefabId = PrefabOf(building);
			if (prefabId == null)
			{
				FrameworkLog.Warn("BuildingSettings.Apply '" + key + "': no building");
				return false;
			}
			Func<GameObject, string, bool> apply;
			// A prefab alias (PrefabAliases) with no entry of its own takes its base's.
			if (texts.TryGetValue(prefabId + "\n" + key, out apply)
				|| texts.TryGetValue(PrefabAliases.BaseOrSelf(prefabId) + "\n" + key, out apply))
			{
				return Run(prefabId, key, () => apply(building, value));
			}
			if (key == NameKey)
			{
				UserNameable nameable = building.GetComponent<UserNameable>();
				if (nameable != null)
				{
					nameable.SetName(value);
					return true;
				}
			}
			FrameworkLog.Warn("BuildingSettings.Apply: " + prefabId + " has no setting '" + key + "'");
			return false;
		}

		/// <summary>
		/// Sets a setting that names another building. False, with one warning in the log, when
		/// either building is null, nobody declared the key for the prefab, or the owner refused
		/// the target. Never throws.
		/// </summary>
		public static bool Link(GameObject building, string key, GameObject target)
		{
			string prefabId = PrefabOf(building);
			if (prefabId == null || target == null)
			{
				FrameworkLog.Warn("BuildingSettings.Link '" + key + "': " + (prefabId == null ? "no building" : "no target"));
				return false;
			}
			Func<GameObject, GameObject, bool> apply;
			if (links.TryGetValue(prefabId + "\n" + key, out apply)
				|| links.TryGetValue(PrefabAliases.BaseOrSelf(prefabId) + "\n" + key, out apply))
			{
				return Run(prefabId, key, () => apply(building, target));
			}
			FrameworkLog.Warn("BuildingSettings.Link: " + prefabId + " has no link setting '" + key + "'");
			return false;
		}

		private static string PrefabOf(GameObject building)
		{
			if (building == null)
			{
				return null;
			}
			KPrefabID id = building.GetComponent<KPrefabID>();
			return id == null ? null : id.PrefabTag.Name;
		}

		private static bool Run(string prefabId, string key, Func<bool> apply)
		{
			try
			{
				if (apply())
				{
					return true;
				}
				FrameworkLog.Warn("BuildingSettings: " + prefabId + " refused '" + key + "'");
			}
			catch (Exception e)
			{
				FrameworkLog.Warn("BuildingSettings: " + prefabId + " '" + key + "' threw: " + e);
			}
			return false;
		}
	}
}
