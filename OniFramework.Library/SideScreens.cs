using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// Adds a side screen to the details panel. ONI has no registration API
	/// for side screens: <c>DetailsScreen.sideScreens</c> is a private serialized list, and every mod
	/// with a side screen patched <c>DetailsScreen.OnPrefabInit</c> to reach it by reflection (the
	/// framework's paint picker and Mod 5's three IC10 screens, each the same thirty lines). Register
	/// from the mod's <c>OnLoad</c>; one fw postfix on <c>OnPrefabInit</c>, applied at the first
	/// registration, adds every registered screen.
	///
	/// The failure stays contained, as it was in each copy: if the list cannot be found, nothing is
	/// added, the error is logged once per details screen, and <c>IsRegistered</c> stays false, so a
	/// caller can keep a fallback (the paint picker keeps its user-menu button).
	/// </summary>
	public static class SideScreens
	{
		private sealed class Entry
		{
			public Type Type;
			public string Name;
			public DetailsScreen.SidescreenTabTypes Tab;
			public Func<GameObject, SideScreenContent> Make;
			public Action<SideScreenContent> Added;
			public SideScreenContent Prefab;
			public bool Registered;
		}

		private static readonly List<Entry> entries = new List<Entry>();
		private static bool installed;

		/// <summary>
		/// Registers side screen <typeparamref name="T"/> under <paramref name="name"/>. The fw makes its
		/// prefab the first time a details screen is built: an inactive, <c>DontDestroyOnLoad</c>
		/// GameObject with a RectTransform, carrying a <typeparamref name="T"/> whose
		/// <c>ContentContainer</c> is that object; then <paramref name="build"/> runs on it (build the
		/// UI there). <paramref name="added"/> runs each time the screen is put into a details
		/// screen's list. Registering the same type twice is ignored.
		/// </summary>
		public static void Register<T>(string name, Action<T> build = null,
			DetailsScreen.SidescreenTabTypes tab = DetailsScreen.SidescreenTabTypes.Config, Action<T> added = null)
			where T : SideScreenContent
		{
			if (entries.Exists(e => e.Type == typeof(T)))
			{
				return;
			}
			entries.Add(new Entry
			{
				Type = typeof(T),
				Name = string.IsNullOrEmpty(name) ? typeof(T).Name : name,
				Tab = tab,
				Make = go =>
				{
					T screen = go.AddComponent<T>();
					screen.ContentContainer = go;
					if (build != null)
					{
						build(screen);
					}
					return screen;
				},
				Added = added == null ? null : (Action<SideScreenContent>)(s => added((T)s)),
			});
			Install();
		}

		/// <summary>True once side screen <typeparamref name="T"/> has been put into a details screen's list.</summary>
		public static bool IsRegistered<T>() where T : SideScreenContent
		{
			Entry e = entries.Find(x => x.Type == typeof(T));
			return e != null && e.Registered;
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
				if (!PatchTable.Declare(PatchTable.OwnerOf(typeof(SideScreens).Assembly), typeof(DetailsScreen), "OnPrefabInit",
					null, PatchKind.Postfix, typeof(SideScreens), nameof(OnPrefabInitPostfix), PatchFlags.Lazy))
				{
					FrameworkLog.Error("SideScreens: could not patch DetailsScreen.OnPrefabInit, so no registered "
						+ "side screen will appear.");
				}
			}
			catch (Exception e)
			{
				FrameworkLog.Error("SideScreens: could not patch DetailsScreen.OnPrefabInit, so no registered "
					+ "side screen will appear: " + e);
			}
		}

		private static void OnPrefabInitPostfix(DetailsScreen __instance)
		{
			List<DetailsScreen.SideScreenRef> screens =
				AccessTools.Field(typeof(DetailsScreen), "sideScreens")?.GetValue(__instance) as List<DetailsScreen.SideScreenRef>;
			if (screens == null)
			{
				FrameworkLog.Error("SideScreens: DetailsScreen.sideScreens is not a List<SideScreenRef>; no "
					+ "registered side screen was added.");
				return;
			}
			foreach (Entry e in entries)
			{
				try
				{
					if (e.Prefab == null)
					{
						// Inactive before the component is added, so the KScreen never runs on the
						// prefab itself; DetailsScreen calls Show() on the clone.
						GameObject go = new GameObject(e.Name, typeof(RectTransform));
						go.SetActive(false);
						UnityEngine.Object.DontDestroyOnLoad(go);
						e.Prefab = e.Make(go);
					}
					if (screens.Exists(s => s != null && s.screenPrefab != null && s.screenPrefab.GetType() == e.Type))
					{
						continue;
					}
					screens.Add(new DetailsScreen.SideScreenRef
					{
						name = e.Name,
						screenPrefab = e.Prefab,
						offset = Vector2.zero,
						tab = e.Tab
					});
					e.Registered = true;
					if (e.Added != null)
					{
						e.Added(e.Prefab);
					}
				}
				catch (Exception ex)
				{
					FrameworkLog.Error("SideScreens: side screen " + e.Name + " was not added: " + ex);
				}
			}
		}
	}
}
