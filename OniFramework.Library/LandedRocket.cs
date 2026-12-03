using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace OniFramework
{
	/// <summary>One module of a landed craft, described before the game exists.</summary>
	public class RocketModuleSpec
	{
		/// <summary>The module's building prefab id, e.g. <c>HydrogenEngineCluster</c>.</summary>
		public string PrefabId;

		/// <summary>
		/// What it is built out of, one element per material slot the building def declares, in
		/// the def's own order. Most rocket modules take a single slot of Steel; a nose cone
		/// takes two (a refined metal and an insulator), and handing a two-slot def one element
		/// builds nothing at all.
		/// </summary>
		public List<SimHashes> Elements = new List<SimHashes> { SimHashes.Steel };

		public float Temperature = 295f;

		/// <summary>
		/// Fraction of the module's maximum hit points it arrives with. 1 is pristine; 0 is
		/// broken and will not work until a duplicant repairs it. Anything below 1 is applied
		/// through <c>BuildingHP.DoDamage</c> rather than <c>SetHitPoints</c>, because only the
		/// former raises the event that puts the building into its damaged state and asks for
		/// the repair.
		/// </summary>
		public float Condition = 1f;

		/// <summary>
		/// Stamps this module's interior from this template instead of the one its prefab names.
		/// Ignored by modules that have no interior. The name is a template path in the same
		/// form <c>TemplateCache</c> takes, so <c>interiors/myShip</c> for a mod's own file and
		/// <c>expansion1::interiors/habitat_medium</c> for one of Klei's.
		/// </summary>
		public string InteriorTemplate;
	}

	/// <summary>A craft that is already on the ground when a world's first duplicants arrive.</summary>
	public class LandedRocketSpec
	{
		/// <summary>The world's file path, e.g. <c>worlds/Mars</c>.</summary>
		public string WorldPath;

		/// <summary>
		/// The pad prefab to stand the craft on. It must already exist on the world -- put it in
		/// the world's <c>startingBaseTemplate</c>, which is also what decides WHERE the craft is,
		/// since the pad is an ordinary building and the template is placed by worldgen.
		/// </summary>
		public string PadPrefabId = "LaunchPad";

		/// <summary>The module stack, bottom first. The bottom one should be an engine.</summary>
		public List<RocketModuleSpec> Modules = new List<RocketModuleSpec>();

		/// <summary>
		/// Hold the colonists' arrival until this craft's interior has been stamped, and spawn
		/// them at whatever printing pod is inside it. With this off they appear at the start
		/// world's own pod in the usual way and the interior is just a room.
		/// </summary>
		public bool ColonistsStartInside = true;

		/// <summary>Open the game looking at the interior rather than at the planet.</summary>
		public bool OpenInsideTheCraft = true;

		/// <summary>How long to wait for the interior before giving up and arriving anyway.</summary>
		public float InteriorTimeoutSeconds = 20f;

		/// <summary>
		/// Called once with the craft's interior world when its stamp has finished, just before
		/// the colonists arrive: the moment to set up what a template cannot carry, through
		/// <see cref="BuildingSettings"/> (a chip's sockets and program, a display's name). Only
		/// with <see cref="ColonistsStartInside"/>, since that is the path that waits for the
		/// interior; on the timeout path it is called if an interior world exists at all.
		/// Exceptions are caught and logged.
		/// </summary>
		public System.Action<WorldContainer> InteriorReady;

		/// <summary>
		/// For a craft with NO printing pod inside: the cell, in the interior world, where the
		/// first colonist stands; each next one stands one cell to the right. Return -1 until the
		/// interior's stamp has placed whatever the cell is found from. Asked once per frame while
		/// the arrival waits, and only while the interior has no pod (a pod always wins). Without a
		/// pod there is no printing afterwards either: no new duplicants, no care packages.
		/// </summary>
		public System.Func<WorldContainer, int> ArrivalCell;
	}

	/// <summary>
	/// Puts a craft on the ground of a world before anybody has flown anything, so a colony can
	/// begin by ARRIVING somewhere rather than by waking up in a hole.
	///
	/// <b>WHY THIS IS NOT A TEMPLATE.</b> Everything else a colony starts with can be stamped by
	/// worldgen, and a rocket module cannot, for two compounding reasons.
	///
	/// A module finds out which craft it belongs to by looking at the module it is attached to:
	/// <c>RocketModuleCluster.OnSpawn</c> calls <c>RegisterWithCraftModuleInterface</c>, which
	/// walks the attachment network for a neighbour that already has a
	/// <c>CraftModuleInterface</c> and copies it. A template stamps a whole stack at once with no
	/// craft in existence, so every module in it finds nothing and none of them is ever part of
	/// anything. Worse, a habitat module does not merely miss out:
	/// <c>ClustercraftExteriorDoor.OnSpawn</c> dereferences <c>CraftInterface</c> to ask for its
	/// interior world, so the first one to wake up takes the null.
	///
	/// Klei's own code never meets this because a rocket is always built upward from a pad:
	/// <c>LaunchPad.AddBaseModule</c> builds the base module, THEN instantiates the Clustercraft
	/// and hands it that module, and every module added afterwards attaches to a stack that
	/// already has a craft on it. This class does exactly that, in exactly that order, once the
	/// world is live. It is reuse of the shipped assembly path, not a reimplementation of it.
	///
	/// <b>THE INTERIOR MAKES ITSELF.</b> Nothing here creates a world. The moment a habitat
	/// module spawns as part of a craft, its own <c>ClustercraftExteriorDoor</c> asks
	/// <c>ClusterManager.CreateRocketInteriorWorld</c> for one, which takes a free 32x32 block of
	/// the cluster grid, stamps the named template into the middle of it and pairs the two doors
	/// through their <c>NavTeleporter</c>s. The only thing this class does to that process is
	/// swap the template name on the way past, so a mod's own cabin can ride inside a stock
	/// module without a new prefab and without patching the module's config for everybody.
	///
	/// <b>WHY THE ARRIVAL IS DEFERRED.</b> <c>NewBaseScreen.Final</c> looks the printing pod up
	/// BY WORLD -- <c>GameUtil.GetTelepad(ClusterManager.Instance.GetStartWorld().id)</c> -- and
	/// spawns the colonists beside whatever it finds. Put the pod inside the craft and that call
	/// finds nothing, because the interior is a world of its own and, worse, it does not exist
	/// yet: <c>TemplateLoader.Stamp</c> runs in phases across frames. So this takes the arrival
	/// over: it assembles the craft, waits for the interior's pod to appear, and then calls the
	/// screen's own spawn with it. Three people then wake up in a pressurised room instead of on
	/// whatever the planet's atmosphere happens to be.
	/// </summary>
	public static class LandedRockets
	{
		private static readonly Dictionary<string, LandedRocketSpec> byWorld =
			new Dictionary<string, LandedRocketSpec>();
		private static bool installed;

		/// <summary>
		/// Armed for exactly one call of <c>CreateRocketInteriorWorld</c>, by the module build
		/// that is about to trigger it. A one-shot rather than a mode, because the same prefab
		/// built later by the player must get its own stock interior.
		/// </summary>
		private static string interiorOverride;

		/// <summary>Declares the craft a world starts with. Registering a world twice replaces it.</summary>
		/// <returns>False, and logs, if the spec is unusable.</returns>
		public static bool Register(LandedRocketSpec spec)
		{
			if (spec == null || string.IsNullOrEmpty(spec.WorldPath))
			{
				FrameworkLog.Warn("LandedRockets.Register needs a spec with a world path. Ignored.");
				return false;
			}
			if (spec.Modules == null || spec.Modules.Count == 0)
			{
				FrameworkLog.Warn("LandedRockets.Register: '" + spec.WorldPath + "' declares no"
					+ " modules, so there would be nothing to land. Ignored.");
				return false;
			}
			byWorld[spec.WorldPath] = spec;
			return true;
		}

		/// <summary>Patches the new-base screen and the interior factory. Idempotent.</summary>
		public static void Install(Harmony harmony)
		{
			if (installed || harmony == null)
			{
				return;
			}
			installed = true;
			// Declared in the patch table.
			PatchTable.Declare(harmony.Id, typeof(NewBaseScreen), "Final", null,
				PatchKind.Prefix, typeof(LandedRockets), "FinalPrefix");
			PatchTable.Declare(harmony.Id, typeof(ClusterManager), "CreateRocketInteriorWorld", null,
				PatchKind.Prefix, typeof(LandedRockets), "InteriorPrefix");
		}

		/// <summary>
		/// Swaps the interior template for the one module we are building right now. Runs for
		/// every rocket in the game and does nothing to any of them unless the token is armed.
		/// </summary>
		private static void InteriorPrefix(ref string interiorTemplateName)
		{
			if (string.IsNullOrEmpty(interiorOverride))
			{
				return;
			}
			interiorTemplateName = interiorOverride;
			interiorOverride = null;
		}

		/// <summary>
		/// Takes the arrival over on a world that starts with a craft. Returning false skips
		/// Klei's <c>Final</c> entirely, so everything it does has to be done here -- see
		/// <see cref="Disembark"/>.
		/// </summary>
		private static bool FinalPrefix(NewBaseScreen __instance)
		{
			LandedRocketSpec spec = SpecForStartWorld();
			if (spec == null)
			{
				return true;
			}
			WorldContainer start = ClusterManager.Instance.GetStartWorld();
			GameObject craft = Assemble(spec, start);
			if (craft == null)
			{
				FrameworkLog.Warn("landed rocket: nothing was assembled on '" + spec.WorldPath
					+ "', so the arrival is being handed back to the game.");
				return true;
			}
			if (!spec.ColonistsStartInside)
			{
				return true;
			}
			WaitForInterior(spec, start, __instance, Time.realtimeSinceStartup);
			return false;
		}

		private static LandedRocketSpec SpecForStartWorld()
		{
			if (byWorld.Count == 0 || ClusterManager.Instance == null)
			{
				return null;
			}
			WorldContainer start = ClusterManager.Instance.GetStartWorld();
			if (start == null || string.IsNullOrEmpty(start.worldName))
			{
				return null;
			}
			LandedRocketSpec spec;
			return byWorld.TryGetValue(start.worldName, out spec) ? spec : null;
		}

		// ------------------------------------------------------------------
		// Assembly
		// ------------------------------------------------------------------

		/// <summary>
		/// Builds the stack bottom-up on the world's pad and puts a Clustercraft around it.
		/// Returns the craft, or null if there was nothing to build it on.
		/// </summary>
		private static GameObject Assemble(LandedRocketSpec spec, WorldContainer start)
		{
			LaunchPad pad = FindPad(spec.PadPrefabId, start);
			if (pad == null)
			{
				FrameworkLog.Warn("landed rocket: no '" + spec.PadPrefabId + "' on world "
					+ (start == null ? -1 : start.id) + ". The world's starting base template is"
					+ " what is supposed to place it.");
				return null;
			}
			GameObject craft = AssembleOn(pad, spec.Modules);
			if (craft != null)
			{
				FrameworkLog.Info("landed rocket: assembled " + spec.Modules.Count + " module(s)"
					+ " on the '" + spec.PadPrefabId + "' of '" + spec.WorldPath + "'.");
			}
			return craft;
		}

		/// <summary>
		/// Builds a module stack bottom-up on <paramref name="pad"/>, in the running game, and puts
		/// a Clustercraft around it: the same assembly the start-world craft gets, for any pad at
		/// any time (a rig's test craft, a scenario's second rocket). The pad must be built and
		/// empty. Interior templates and <see cref="RocketModuleSpec.Condition"/> apply exactly as
		/// they do for a start-world craft. Returns the craft, or null if nothing was built.
		/// </summary>
		public static GameObject AssembleOn(LaunchPad pad, IList<RocketModuleSpec> modules)
		{
			if (pad == null || modules == null || modules.Count == 0)
			{
				FrameworkLog.Warn("LandedRockets.AssembleOn needs a pad and at least one module.");
				return null;
			}
			if (pad.LandedRocket != null)
			{
				FrameworkLog.Warn("LandedRockets.AssembleOn: the pad at cell " + Grid.PosToCell(pad)
					+ " already holds a craft. Nothing built.");
				return null;
			}

			// The pad knows where the bottom of a rocket goes; asking it is what keeps this in
			// step with `baseModulePosition` instead of repeating the offset here.
			int cell = pad.RocketBottomPosition;
			GameObject craft = null;
			GameObject below = null;

			for (int i = 0; i < modules.Count; i++)
			{
				RocketModuleSpec module = modules[i];
				BuildingDef def = Assets.GetBuildingDef(module.PrefabId);
				if (def == null)
				{
					FrameworkLog.Warn("landed rocket: no building def '" + module.PrefabId
						+ "', so the stack stops here.");
					break;
				}
				if (below != null)
				{
					int next = AttachCell(below);
					if (next < 0)
					{
						FrameworkLog.Warn("landed rocket: '" + modules[i - 1].PrefabId
							+ "' has no attachment point, so '" + module.PrefabId
							+ "' has nowhere to sit. The stack stops here.");
						break;
					}
					cell = next;
				}

				// ARMED BEFORE THE BUILD AND CLEARED BY THE READER, not here. A
				// KMonoBehaviour's OnSpawn is deferred, so the door does not ask for its
				// interior while Build is still on the stack -- clearing the token on the next
				// line would disarm it before anything had read it.
				if (!string.IsNullOrEmpty(module.InteriorTemplate))
				{
					interiorOverride = module.InteriorTemplate;
				}

				List<Tag> elements = Materials(def, module);
				GameObject go = elements == null ? null : def.Build(cell, Orientation.Neutral,
					null, elements, module.Temperature, true, GameClock.Instance.GetTime());
				if (go == null)
				{
					FrameworkLog.Warn("landed rocket: '" + module.PrefabId + "' refused to build"
						+ " at cell " + cell + ". The stack stops here.");
					break;
				}

				RocketModuleCluster cluster = go.GetComponent<RocketModuleCluster>();
				if (cluster != null)
				{
					if (craft == null)
					{
						// Exactly LaunchPad.AddBaseModule's order: the base module first, then
						// the craft around it, then Land(pad, forceGrounded) through Init.
						craft = Util.KInstantiate(Assets.GetPrefab("Clustercraft"));
						craft.SetActive(true);
						Clustercraft clustercraft = craft.GetComponent<Clustercraft>();
						clustercraft.GetComponent<CraftModuleInterface>().AddModule(cluster);
						clustercraft.Init(pad.GetMyWorldLocation(), pad);
					}
					else
					{
						// EVERY module is handed to the craft here rather than being left to
						// find it for itself. `RocketModuleCluster.OnSpawn` would do it through
						// `RegisterWithCraftModuleInterface`, but that is a DEFERRED OnSpawn and
						// so is `ClustercraftExteriorDoor.OnSpawn`, which dereferences
						// `CraftInterface` the moment it runs -- and nothing orders those two
						// against each other. Setting it now removes the race instead of
						// betting on it. The self-registration is gated on `CraftInterface ==
						// null`, so it will not run and there is no double add.
						craft.GetComponent<CraftModuleInterface>().AddModule(cluster);
					}
				}

				Damage(go, module.Condition, module.PrefabId);
				below = go;
			}

			if (craft != null)
			{
				Reveal(pad, below);
			}
			return craft;
		}

		/// <summary>
		/// One element tag per material slot the def declares. A def's
		/// <c>MaterialCategory</c> is the list of slots -- a nose cone's is
		/// <c>{ RefinedMetal, Insulator }</c> -- and <c>BuildingDef.Build</c> indexes
		/// <c>selected_elements</c> by slot, so a short list is a build that silently produces
		/// nothing. Missing slots are padded with the last element given, which is wrong for a
		/// two-material building and says so.
		/// </summary>
		private static List<Tag> Materials(BuildingDef def, RocketModuleSpec module)
		{
			List<Tag> tags = new List<Tag>();
			List<SimHashes> chosen = module.Elements;
			if (chosen == null || chosen.Count == 0)
			{
				chosen = new List<SimHashes> { SimHashes.Steel };
			}
			int slots = (def.MaterialCategory == null || def.MaterialCategory.Length == 0)
				? 1 : def.MaterialCategory.Length;
			for (int i = 0; i < slots; i++)
			{
				SimHashes element = chosen[Mathf.Min(i, chosen.Count - 1)];
				if (i >= chosen.Count)
				{
					FrameworkLog.Warn("landed rocket: '" + module.PrefabId + "' wants " + slots
						+ " materials and was given " + chosen.Count + "; slot " + i
						+ " is being filled with " + element + ".");
				}
				Element found = ElementLoader.FindElementByHash(element);
				if (found == null)
				{
					FrameworkLog.Warn("landed rocket: no element " + element + " for '"
						+ module.PrefabId + "'.");
					return null;
				}
				tags.Add(found.tag);
			}
			return tags;
		}

		private static LaunchPad FindPad(string prefabId, WorldContainer start)
		{
			if (start == null)
			{
				return null;
			}
			foreach (LaunchPad pad in Components.LaunchPads.Items)
			{
				if (pad == null || pad.GetMyWorldId() != start.id)
				{
					continue;
				}
				KPrefabID id = pad.GetComponent<KPrefabID>();
				if (id != null && !string.IsNullOrEmpty(prefabId) && id.PrefabTag.Name != prefabId)
				{
					continue;
				}
				return pad;
			}
			return null;
		}

		/// <summary>
		/// The cell a module stacked on top of this one has to occupy.
		///
		/// It is not "the cell above": <c>BuildingAttachPoint.TryAttachEmptyHardpoints</c> matches
		/// an attachment by comparing <c>Grid.OffsetCell(below, point.position)</c> against the
		/// candidate's own cell exactly, so a module placed anywhere else is a module that is not
		/// attached to anything -- which looks right and behaves as two separate rockets.
		/// </summary>
		private static int AttachCell(GameObject below)
		{
			BuildingAttachPoint attach = below.GetComponent<BuildingAttachPoint>();
			if (attach == null || attach.points == null || attach.points.Length == 0)
			{
				return -1;
			}
			return Grid.OffsetCell(Grid.PosToCell(below), attach.points[0].position);
		}

		/// <summary>
		/// Brings a module down to a fraction of its hit points. <c>DoDamage</c> rather than
		/// <c>SetHitPoints</c> on purpose: the state machine that shows a building as damaged and
		/// puts a repair chore on the board transitions on the damage EVENT, and the setter does
		/// not raise it. A module quietly holding 1 hit point is not a damaged module, it is a
		/// working one that is about to break.
		/// </summary>
		private static void Damage(GameObject go, float condition, string prefabId)
		{
			if (condition >= 1f)
			{
				return;
			}
			BuildingHP hp = go.GetComponent<BuildingHP>();
			if (hp == null)
			{
				FrameworkLog.Warn("landed rocket: '" + prefabId + "' has no BuildingHP, so it"
					+ " cannot arrive damaged.");
				return;
			}
			int max = hp.MaxHitPoints;
			int target = Mathf.Clamp(Mathf.RoundToInt(max * Mathf.Clamp01(condition)), 0, max);
			hp.DoDamage(max - target);
			// Log what the module holds, not the target: every rocket module is Invincible
			// (BuildingTemplates), and BuildingHP.DoDamage is a no-op on it.
			if (hp.invincible)
			{
				FrameworkLog.Warn("landed rocket: '" + prefabId + "' is invincible (rocket modules are),"
					+ " so Condition " + condition + " does nothing; it arrives at " + hp.HitPoints + "/" + max
					+ " hit points.");
				return;
			}
			FrameworkLog.Info("landed rocket: '" + prefabId + "' arrives at " + hp.HitPoints + "/" + max
				+ " hit points.");
		}

		/// <summary>
		/// Uncovers the craft. The start template's own reveal is a circle around
		/// <c>baseStartPos</c> sized for a base, and a rocket is taller than that circle -- so
		/// without this the colony's own ship is half in the fog.
		/// </summary>
		private static void Reveal(LaunchPad pad, GameObject top)
		{
			if (pad == null)
			{
				return;
			}
			Grid.CellToXY(Grid.PosToCell(pad), out int padX, out int padY);
			int height = 8;
			if (top != null)
			{
				Grid.CellToXY(Grid.PosToCell(top), out int _, out int topY);
				height = Mathf.Max(height, topY - padY + 6);
			}
			GridVisibility.Reveal(padX, padY + height / 2, height, height);
		}

		// ------------------------------------------------------------------
		// Arrival
		// ------------------------------------------------------------------

		/// <summary>
		/// Polls for the craft's interior, then lets the colonists off. The interior is not
		/// instant: <c>TemplateLoader.Stamp</c> runs its phases over several frames, so the
		/// printing pod inside it does not exist when the module that asked for it returns.
		///
		/// The wait is measured from <paramref name="since"/> on the real-time clock, not summed
		/// from frame deltas: <c>Scheduler.Update</c> pops entries while they
		/// are due, up to the count it started with, so a next-frame entry scheduled from its own
		/// callback is due again at once and runs several times in one update. A sum of
		/// <c>Time.unscaledDeltaTime</c> then counted the same slow loading frames over and over and gave
		/// up after 2.2 s of wall clock (run 20261016-145918, archive d1fe8c11).
		/// </summary>
		private static void WaitForInterior(LandedRocketSpec spec, WorldContainer start,
			NewBaseScreen screen, float since)
		{
			GameObject telepad = InteriorTelepad(start);
			if (telepad != null)
			{
				RaiseInteriorReady(spec, ClusterManager.Instance.GetWorld(telepad.GetMyWorldId()));
				Disembark(spec, screen, telepad);
				return;
			}
			WorldContainer podless = spec.ArrivalCell != null ? InteriorWorld(start) : null;
			int arrival = podless != null ? ArrivalCellOf(spec, podless) : -1;
			if (arrival >= 0)
			{
				RaiseInteriorReady(spec, podless);
				DisembarkAt(spec, screen, podless, arrival);
				return;
			}
			if (Time.realtimeSinceStartup - since >= spec.InteriorTimeoutSeconds || GameScheduler.Instance == null)
			{
				FrameworkLog.Warn("landed rocket: the interior of the craft on '" + spec.WorldPath
					+ "' did not appear within " + spec.InteriorTimeoutSeconds + "s, so the"
					+ " colonists are arriving at whatever pod the start world has.");
				RaiseInteriorReady(spec, InteriorWorld(start));
				Disembark(spec, screen, GameUtil.GetTelepad(start.id));
				return;
			}
			GameScheduler.Instance.ScheduleNextFrame("LandedRocketInterior", delegate
			{
				WaitForInterior(spec, start, screen, since);
			});
		}

		private static void RaiseInteriorReady(LandedRocketSpec spec, WorldContainer interior)
		{
			if (spec.InteriorReady == null || interior == null)
			{
				return;
			}
			try
			{
				spec.InteriorReady(interior);
			}
			catch (System.Exception e)
			{
				FrameworkLog.Warn("landed rocket: InteriorReady for '" + spec.WorldPath + "' threw: " + e);
			}
		}

		/// <summary>The first interior world whose door stands on this world, or null.</summary>
		private static WorldContainer InteriorWorld(WorldContainer start)
		{
			if (ClusterManager.Instance == null || start == null)
			{
				return null;
			}
			foreach (WorldContainer world in ClusterManager.Instance.WorldContainers)
			{
				if (world != null && world.IsModuleInterior && world.ParentWorldId == start.id)
				{
					return world;
				}
			}
			return null;
		}

		/// <summary>
		/// The printing pod of an interior belonging to this world, or null while there is none.
		/// An interior's <c>ParentWorldId</c> is set to the world its exterior door stands on by
		/// <c>ClustercraftExteriorDoor.PairWithInteriorDoor</c>, which is also the last thing the
		/// creation callback does -- so a world that answers here is one that has finished.
		/// </summary>
		private static GameObject InteriorTelepad(WorldContainer start)
		{
			if (ClusterManager.Instance == null || start == null)
			{
				return null;
			}
			foreach (WorldContainer world in ClusterManager.Instance.WorldContainers)
			{
				if (world == null || !world.IsModuleInterior || world.ParentWorldId != start.id)
				{
					continue;
				}
				GameObject telepad = GameUtil.GetTelepad(world.id);
				if (telepad != null)
				{
					return telepad;
				}
			}
			return null;
		}

		/// <summary>
		/// Everything <c>NewBaseScreen.Final</c> does, with our telepad instead of its own.
		/// <c>SpawnMinions</c> is private and reads two instance fields, so it is called on the
		/// screen rather than copied -- the starting stats and the cluster layout are its
		/// business, and duplicating that is how the two drift apart.
		/// </summary>
		private static void Disembark(LandedRocketSpec spec, NewBaseScreen screen, GameObject telepad)
		{
			if (SpeedControlScreen.Instance != null)
			{
				SpeedControlScreen.Instance.Unpause(false);
			}
			if (telepad != null && screen != null)
			{
				Traverse.Create(screen).Method("SpawnMinions", new object[] { telepad }).GetValue();
				int worldId = Grid.WorldIdx[Grid.PosToCell(telepad)];
				if (spec.OpenInsideTheCraft && ClusterManager.Instance != null)
				{
					ClusterManager.Instance.SetActiveWorld(worldId);
				}
				FrameworkLog.Info("landed rocket: the colonists of '" + spec.WorldPath
					+ "' disembarked on world " + worldId + ".");
			}
			else
			{
				FrameworkLog.Warn("landed rocket: no printing pod anywhere for '" + spec.WorldPath
					+ "', so no colonists were placed.");
			}
			// Whatever happened, nothing else should inherit our interior. The token is normally
			// consumed by the door that asked for it; this is the case where no door ever did.
			interiorOverride = null;
			if (Game.Instance != null)
			{
				Game.Instance.baseAlreadyCreated = true;
			}
			if (screen != null)
			{
				screen.Deactivate();
			}
		}

		private static int ArrivalCellOf(LandedRocketSpec spec, WorldContainer interior)
		{
			try
			{
				int cell = spec.ArrivalCell(interior);
				return Grid.IsValidCell(cell) ? cell : -1;
			}
			catch (System.Exception e)
			{
				FrameworkLog.Warn("landed rocket: ArrivalCell for '" + spec.WorldPath + "' threw: " + e);
				spec.ArrivalCell = null;
				return -1;
			}
		}

		/// <summary>
		/// <see cref="Disembark"/> for a craft with no printing pod. <c>SpawnMinions</c> cannot be
		/// reused here: it dereferences the pod's Telepad unguarded at its end
		/// (<c>component.ScheduleNewBaseEvents()</c>, NewBaseScreen.SpawnMinions), so handed anything
		/// else it throws after the colonists exist and skips <c>SetDupeVisited</c>. So its loop is
		/// done here, step for step, with the cell in place of the pod's, and the two things the pod
		/// did for them done directly: the "A New Hope" effect on the pod's own schedule
		/// (Telepad.ScheduleNewBaseEvents, 3 s + 0.5 s each), and a bionic colonist's spare power
		/// banks and gear oil (Telepad.StatesInstance.SpawnExtraPowerBanks: five
		/// DisposableElectrobank_RawMetal and one LubricationStick each), laid at the arrival cell
		/// without the pod's animation. <see cref="StartingEquipment"/> rides <c>SpawnMinions</c>
		/// as a postfix, so it is called here the same way.
		/// </summary>
		private static void DisembarkAt(LandedRocketSpec spec, NewBaseScreen screen, WorldContainer interior, int cell)
		{
			if (SpeedControlScreen.Instance != null)
			{
				SpeedControlScreen.Instance.Unpause(false);
			}
			ITelepadDeliverable[] stats = screen == null ? null
				: Traverse.Create(screen).Field("m_minionStartingStats").GetValue<ITelepadDeliverable[]>();
			int placed = 0;
			if (stats != null)
			{
				Grid.CellToXY(cell, out int x, out int y);
				Klei.AI.Effect aNewHope = Db.Get().effects.Get("AnewHope");
				for (int i = 0; i < stats.Length; i++)
				{
					MinionStartingStats obj = stats[i] as MinionStartingStats;
					if (obj == null)
					{
						continue;
					}
					int at = Grid.XYToCell(x + i, y);
					GameObject prefab = Assets.GetPrefab(BaseMinionConfig.GetMinionIDForModel(obj.personality.model));
					GameObject minion = Util.KInstantiate(prefab);
					minion.name = prefab.name;
					Immigration.Instance.ApplyDefaultPersonalPriorities(minion);
					minion.transform.SetLocalPosition(Grid.CellToPosCBC(at, Grid.SceneLayer.Move));
					minion.SetActive(true);
					obj.Apply(minion);
					placed++;
					if (GameScheduler.Instance != null && aNewHope != null)
					{
						GameScheduler.Instance.Schedule("ANewHope", 3f + 0.5f * i, delegate (object m)
						{
							GameObject go = m as GameObject;
							if (go != null)
							{
								go.GetComponent<Klei.AI.Effects>().Add(aNewHope, true);
							}
						}, minion);
					}
					if (obj.personality.model == GameTags.Minions.Models.Bionic)
					{
						for (int b = 0; b < 5; b++)
						{
							Drop("DisposableElectrobank_RawMetal", at);
						}
						Drop("LubricationStick", at);
					}
				}
				StartingEquipment.AfterSpawnMinions();
				interior.SetDupeVisited();
				if (spec.OpenInsideTheCraft && ClusterManager.Instance != null)
				{
					ClusterManager.Instance.SetActiveWorld(interior.id);
				}
			}
			FrameworkLog.Info("landed rocket: " + placed + " colonist(s) of '" + spec.WorldPath
				+ "' disembarked at cell " + cell + " of world " + interior.id + " (no printing pod).");
			interiorOverride = null;
			if (Game.Instance != null)
			{
				Game.Instance.baseAlreadyCreated = true;
			}
			if (screen != null)
			{
				screen.Deactivate();
			}
		}

		private static void Drop(string prefabId, int cell)
		{
			GameObject prefab = Assets.GetPrefab(prefabId);
			if (prefab == null)
			{
				return;
			}
			GameObject item = Util.KInstantiate(prefab, Grid.CellToPosCBC(cell, Grid.SceneLayer.Ore));
			item.SetActive(true);
		}
	}
}
