using System;
using System.Collections.Generic;

namespace OniFramework
{
	/// <summary>
	/// The game's lifecycle points as events. Without this hook, 30 patches in
	/// the flagship mods would be a postfix or prefix on one of these six Klei methods; 16 of them on
	/// <c>Game.OnSpawn</c> alone. Subscribe from the
	/// mod's <c>OnLoad</c> instead of patching the method.
	///
	/// Each event owns one Harmony patch, applied at its first subscription; see
	/// <see cref="HookList{T}"/> for the order handlers run in and what happens when one throws.
	/// </summary>
	public static class GameEvents
	{
		// Declared in the patch table.
		private static readonly HookList<System.Action> dbInitialized = new HookList<System.Action>("GameEvents.DbInitialized",
			h => PatchTable.Declare(PatchTable.OwnerOf(typeof(GameEvents).Assembly), typeof(Db), "Initialize", null,
				PatchKind.Postfix, typeof(GameEvents), nameof(DbInitializePostfix), PatchFlags.Lazy));

		private static readonly HookList<System.Action> buildingsLoaded = new HookList<System.Action>("GameEvents.BuildingsLoaded",
			h => PatchTable.Declare(PatchTable.OwnerOf(typeof(GameEvents).Assembly), typeof(GeneratedBuildings), "LoadGeneratedBuildings", null,
				PatchKind.Postfix, typeof(GameEvents), nameof(LoadGeneratedBuildingsPostfix), PatchFlags.Lazy));

		private static readonly HookList<Action<BuildingDef>> buildingDefAdded = new HookList<Action<BuildingDef>>(
			"GameEvents.BuildingDefAdded",
			h => PatchTable.Declare(PatchTable.OwnerOf(typeof(GameEvents).Assembly), typeof(Assets), "AddBuildingDef", null,
				PatchKind.Postfix, typeof(GameEvents), nameof(AddBuildingDefPostfix), PatchFlags.Lazy));

		private static readonly HookList<System.Action> gameSpawned = new HookList<System.Action>("GameEvents.GameSpawned",
			h => PatchTable.Declare(PatchTable.OwnerOf(typeof(GameEvents).Assembly), typeof(Game), "OnSpawn", null,
				PatchKind.Postfix, typeof(GameEvents), nameof(GameOnSpawnPostfix), PatchFlags.Lazy));

		private static readonly HookList<System.Action> frameStarting = new HookList<System.Action>("GameEvents.FrameStarting",
			h => PatchTable.Declare(PatchTable.OwnerOf(typeof(GameEvents).Assembly), typeof(Game), "Update", null,
				PatchKind.Prefix, typeof(GameEvents), nameof(GameUpdatePrefix), PatchFlags.Lazy));

		private static readonly HookList<System.Action> frameEnded = new HookList<System.Action>("GameEvents.FrameEnded",
			h => PatchTable.Declare(PatchTable.OwnerOf(typeof(GameEvents).Assembly), typeof(Game), "Update", null,
				PatchKind.Postfix, typeof(GameEvents), nameof(GameUpdatePostfix), PatchFlags.Lazy));

		private static readonly HookList<Action<MainMenu>> mainMenuSpawning = new HookList<Action<MainMenu>>(
			"GameEvents.MainMenuSpawning",
			h => PatchTable.Declare(PatchTable.OwnerOf(typeof(GameEvents).Assembly), typeof(MainMenu), "OnSpawn", null,
				PatchKind.Prefix, typeof(GameEvents), nameof(MainMenuOnSpawnPrefix), PatchFlags.Lazy));

		/// <summary>After <c>Db.Initialize</c>: the database (techs, skills, status items, ...) is
		/// built. Once per launch.</summary>
		public static event System.Action DbInitialized
		{
			add { dbInitialized.Add(value); }
			remove { dbInitialized.Remove(value); }
		}

		/// <summary>After <c>GeneratedBuildings.LoadGeneratedBuildings</c>: every building config has
		/// been registered and its def added. Once per launch.</summary>
		public static event System.Action BuildingsLoaded
		{
			add { buildingsLoaded.Add(value); }
			remove { buildingsLoaded.Remove(value); }
		}

		/// <summary>After <c>Assets.AddBuildingDef</c>, once per building def, with that def.</summary>
		public static event Action<BuildingDef> BuildingDefAdded
		{
			add { buildingDefAdded.Add(value); }
			remove { buildingDefAdded.Remove(value); }
		}

		/// <summary>After <c>Game.OnSpawn</c>: a world has loaded or been generated and the
		/// <c>Game</c> exists (<c>Game.Instance</c>). Once per game load, so a handler that creates
		/// objects runs again on every load, as a <c>Game.OnSpawn</c> postfix did.</summary>
		public static event System.Action GameSpawned
		{
			add { gameSpawned.Add(value); }
			remove { gameSpawned.Remove(value); }
		}

		/// <summary>Before <c>Game.Update</c>, every rendered frame while a game is loaded.</summary>
		public static event System.Action FrameStarting
		{
			add { frameStarting.Add(value); }
			remove { frameStarting.Remove(value); }
		}

		/// <summary>After <c>Game.Update</c>, every rendered frame while a game is loaded.</summary>
		public static event System.Action FrameEnded
		{
			add { frameEnded.Add(value); }
			remove { frameEnded.Remove(value); }
		}

		/// <summary>Before <c>MainMenu.OnSpawn</c>, with the menu, each time the main menu
		/// appears.</summary>
		public static event Action<MainMenu> MainMenuSpawning
		{
			add { mainMenuSpawning.Add(value); }
			remove { mainMenuSpawning.Remove(value); }
		}

		// ------------------------------------------------------------------ the patches

		private static void Run(HookList<System.Action> hook)
		{
			foreach (System.Action a in hook.Handlers)
			{
				try
				{
					a();
				}
				catch (Exception e)
				{
					hook.Fail(a, e);
				}
			}
		}

		private static void Run<TArg>(HookList<Action<TArg>> hook, TArg arg)
		{
			foreach (Action<TArg> a in hook.Handlers)
			{
				try
				{
					a(arg);
				}
				catch (Exception e)
				{
					hook.Fail(a, e);
				}
			}
		}

		private static void DbInitializePostfix()
		{
			Run(dbInitialized);
		}

		private static void LoadGeneratedBuildingsPostfix()
		{
			Run(buildingsLoaded);
		}

		private static void AddBuildingDefPostfix(BuildingDef def)
		{
			Run(buildingDefAdded, def);
		}

		private static void GameOnSpawnPostfix()
		{
			Run(gameSpawned);
		}

		private static void GameUpdatePrefix()
		{
			Run(frameStarting);
		}

		private static void GameUpdatePostfix()
		{
			Run(frameEnded);
		}

		private static void MainMenuOnSpawnPrefix(MainMenu __instance)
		{
			Run(mainMenuSpawning, __instance);
		}
	}
}
