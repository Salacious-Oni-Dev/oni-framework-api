using System.Collections;
using HarmonyLib;
using Klei.CustomSettings;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// Starts a new game by itself, so that a change to worldgen or to a colony's opening state
	/// can be tested without a person clicking through four screens.
	///
	/// <b>WHY THIS EXISTS.</b> Everything this framework does to the start of a game -- the
	/// surface it shapes, the base it places, the crates it fills, the suits it puts on people --
	/// happens once, during a sequence that only a human was able to trigger. The existing run
	/// harness can only load a save that already exists, and a save carries the old behaviour
	/// baked in, so it cannot test any of it. The result was a loop where every attempt cost a
	/// person four clicks and a wait, and a wrong guess cost the same again.
	///
	/// <b>WHAT IT DRIVES.</b> The main menu's own New Game, then each screen in turn by calling
	/// exactly what its button calls: the playstyle card, the launch button, and the duplicant
	/// screen's proceed. The base screen needs nothing -- it spawns the colony the moment it
	/// activates. Nothing here simulates input; it is the same code path a click reaches.
	///
	/// <b>ARMED ONLY BY A COMMAND LINE FLAG</b>, <c>--framework-newgame &lt;playstyleId&gt;</c>,
	/// so a player's game can never wander into it. The case-sensitive id <c>Survival</c>
	/// falls back to vanilla Survival when no registered playstyle matches, selecting the
	/// base-game/classic cluster category if that screen appears.
	/// </summary>
	public static class NewGameAutopilot
	{
		// Accepts registered playstyle ids, or case-sensitive Survival for the vanilla flow.
		private const string Flag = "--framework-newgame";

		/// <summary>
		/// <c>--framework-newgame-seed &lt;int&gt;</c>: the worldgen seed to launch with instead
		/// of the world screen's random roll. Ignored unless it parses as an integer.
		/// </summary>
		private const string SeedFlag = "--framework-newgame-seed";

		private static string seed;

		/// <summary>One embark per process. The duplicant screen can spawn more than once.</summary>
		private static bool embarked;

		private static string wanted;
		private static bool installed;

		/// <summary>Reads the command line and patches the main menu if the flag is there.</summary>
		public static void Install(Harmony harmony)
		{
			if (installed || harmony == null)
			{
				return;
			}
			installed = true;

			string[] args = System.Environment.GetCommandLineArgs();
			for (int i = 0; i < args.Length; i++)
			{
				if (args[i] == Flag && i + 1 < args.Length)
				{
					wanted = args[i + 1];
				}
				else if (args[i].StartsWith(Flag + "="))
				{
					wanted = args[i].Substring(Flag.Length + 1);
				}
				else if (args[i] == SeedFlag && i + 1 < args.Length
					&& int.TryParse(args[i + 1], out int _))
				{
					seed = args[i + 1];
				}
				else if (args[i] == AllowTraitsFlag && i + 1 < args.Length)
				{
					allowTraits = args[i + 1];
				}
			}
			if (string.IsNullOrEmpty(wanted))
			{
				return;
			}
			FrameworkLog.Info("autopilot: armed for playstyle '" + wanted + "'.");
			// Declared in the patch table.
			PatchTable.Declare(harmony.Id, typeof(MainMenu), "OnSpawn", null,
				PatchKind.Postfix, typeof(NewGameAutopilot), "MenuPostfix");
			PatchTable.Declare(harmony.Id, typeof(MinionSelectScreen), "OnSpawn", null,
				PatchKind.Postfix, typeof(NewGameAutopilot), "MinionSpawnPostfix");
			PatchTable.Declare(harmony.Id, typeof(WattsonMessage), "OnActivate", null,
				PatchKind.Postfix, typeof(NewGameAutopilot), "IntroPostfix");
			BanGasTraits(harmony);
			if (!string.IsNullOrEmpty(seed))
			{
				SeedTheCrew(harmony);
			}
		}

		// ------------------------------------------------------------------ the gas-trait ban

		/// <summary>
		/// <c>--framework-allow-traits &lt;id,id,...|all&gt;</c>: lets the named traits back into an
		/// autopilot crew roll (see <see cref="BanGasTraits"/>). For the one test that is about them.
		/// </summary>
		private const string AllowTraitsFlag = "--framework-allow-traits";

		private static string allowTraits;

		/// <summary>The trait ids an autopilot crew never rolls; built once the Db exists.</summary>
		private static System.Collections.Generic.HashSet<string> bannedTraits;

		/// <summary>
		/// <b>A TEST CREW BREATHES LIKE THREE STANDARD DUPLICANTS</b>. Every new game
		/// the autopilot starts (that is, every rig and dev-environment new game) rerolls any candidate
		/// carrying a trait that changes how much gas a duplicant takes in or puts out, seeded or not:
		/// every trait with a modifier on <c>AirConsumptionRate</c> (read from the Db, so Mouth
		/// Breather, Diver's Lungs, Deeper Diver's Lungs and Ellie's congenital trait today, and any
		/// trait a later update or mod adds), plus Flatulence, which emits gas through its own component.
		/// A Mouth Breather is a third more oxygen for a crew of three; on Mars a4m seed 2 (archive
		/// a6504e04) that failed the lander airlock and was read as an R2 regression, and it had thrown
		/// off gas tests before.
		///
		/// <b>WHERE.</b> Klei's own reroll: <c>CharacterContainer.GenerateCharacter</c> rolls again, up to
		/// 20 times, while <c>IsCharacterInvalid()</c> is true (it already does so for a duplicate
		/// personality). A postfix makes a banned trait invalid too, so the crew is still Klei's roll from
		/// Klei's distribution, minus the banned candidates. <see cref="LogCrew"/> says so if all 20 fail.
		///
		/// <b>RE-ENABLE</b> with <c>--framework-allow-traits MouthBreather,Flatulence</c> (or <c>all</c>)
		/// for a test that is about those traits; the log names the ban at every launch, so a test that
		/// needs them knows they are off.
		/// </summary>
		private static void BanGasTraits(Harmony harmony)
		{
			if (string.Equals(allowTraits, "all", System.StringComparison.OrdinalIgnoreCase))
			{
				FrameworkLog.Info("autopilot: gas-trait ban OFF (" + AllowTraitsFlag + " all).");
				return;
			}
			try
			{
				// Declared in the patch table.
				if (!PatchTable.Declare(harmony.Id, typeof(CharacterContainer), "IsCharacterInvalid", null,
					PatchKind.Postfix, typeof(NewGameAutopilot), nameof(InvalidPostfix)))
				{
					FrameworkLog.Warn("autopilot: could not ban the gas traits, so the crew roll may draw them (patch table MISSING).");
				}
			}
			catch (System.Exception e)
			{
				FrameworkLog.Warn("autopilot: could not ban the gas traits, so the crew roll may draw them: " + e);
			}
		}

		private static System.Collections.Generic.HashSet<string> BannedTraits()
		{
			if (bannedTraits != null)
			{
				return bannedTraits;
			}
			var allowed = new System.Collections.Generic.HashSet<string>(
				(allowTraits ?? "").Split(new[] { ',' }, System.StringSplitOptions.RemoveEmptyEntries));
			var banned = new System.Collections.Generic.HashSet<string>();
			// Every dupe carries its model's base trait (Klei's MinionStartingStats), and that trait is what sets the
			// base AirConsumptionRate, so it is never a ban (a4o-crew seed 2, archive 3c6a2dcb: all three dupes burned
			// Klei's 20 rerolls on MinionBaseTrait and the ban kept nothing out).
			var baseTraits = new System.Collections.Generic.HashSet<string>();
			foreach (Tag model in GameTags.Minions.Models.AllModels)
			{
				baseTraits.Add(BaseMinionConfig.GetMinionBaseTraitIDForModel(model));
			}
			foreach (Klei.AI.Trait t in Db.Get().traits.resources)
			{
				if (t == null || baseTraits.Contains(t.Id))
				{
					continue;
				}
				bool gas = t.Id == "Flatulence";
				if (t.SelfModifiers != null)
				{
					foreach (Klei.AI.AttributeModifier m in t.SelfModifiers)
					{
						if (m != null && m.AttributeId == "AirConsumptionRate")
						{
							gas = true;
						}
					}
				}
				if (gas && !allowed.Contains(t.Id))
				{
					banned.Add(t.Id);
				}
			}
			bannedTraits = banned;
			FrameworkLog.Info("autopilot: gas-trait ban: the crew roll never keeps "
				+ string.Join(",", new System.Collections.Generic.List<string>(banned).ToArray())
				+ (allowed.Count > 0 ? " (allowed back: " + allowTraits + ")" : "")
				+ "; re-enable with " + AllowTraitsFlag + " <ids|all>.");
			return banned;
		}

		/// <summary>The banned trait the candidate carries, or null.</summary>
		private static string BannedTraitOf(MinionStartingStats stats)
		{
			if (stats == null || stats.Traits == null)
			{
				return null;
			}
			System.Collections.Generic.HashSet<string> banned = BannedTraits();
			// The personality's congenital trait (Ellie's, in Klei's MinionStartingStats) is its own field.
			if (stats.congenitaltrait != null && banned.Contains(stats.congenitaltrait.Id))
			{
				return stats.congenitaltrait.Id;
			}
			foreach (Klei.AI.Trait t in stats.Traits)
			{
				if (t != null && banned.Contains(t.Id))
				{
					return t.Id;
				}
			}
			return null;
		}

		private static void InvalidPostfix(MinionStartingStats ___stats, ref bool __result)
		{
			if (!__result && BannedTraitOf(___stats) != null)
			{
				__result = true;
			}
		}

		// ------------------------------------------------------------------ the crew roll

		/// <summary>The crew rolls made so far under a seed; each roll gets its own stream.</summary>
		private static int crewRolls;

		private static readonly System.Reflection.FieldInfo UtilRandom = AccessTools.Field(typeof(Util), "random");

		/// <summary>
		/// <b>THE SEED ALSO PINS THE CREW</b>. The worldgen seed alone left the three
		/// starting duplicants to the wall clock, so two seed-2 runs landed different crews with different
		/// traits: Klei's roll draws on UnityEngine.Random (the personality, <c>Personalities.GetRandom</c>
		/// via <c>Util.GetRandom</c>, and the voice), on <c>Util.random</c> (a static <c>KRandom</c> seeded
		/// from <c>Environment.TickCount</c>, used by <c>Util.GaussianRandom</c> and <c>Shuffle</c>), and on a
		/// fresh <c>new KRandom()</c> in <c>MinionStartingStats.GenerateTraits</c>, also clock-seeded. A Mouth
		/// Breather in one crew and not the other is a third more oxygen drawn, which on Mars a4m seed 2
		/// (archive a6504e04, Ashkan's crew: 0.0080 kg/s of breath CO2 against 0.0060 for three standard
		/// duplicants in every other run) failed the lander airlock and was read as a regression.
		///
		/// So while <c>CharacterContainer.GenerateCharacter</c> runs under a seed, all three are seeded from
		/// the seed and the roll's index, and UnityEngine.Random and <c>Util.random</c> are put back after,
		/// so nothing outside the roll sees a different stream. Armed only with
		/// <c>--framework-newgame-seed</c>; a player's game never takes this path.
		/// </summary>
		private static void SeedTheCrew(Harmony harmony)
		{
			if (UtilRandom == null)
			{
				FrameworkLog.Warn("autopilot: Util.random is gone, so the crew roll stays unseeded.");
				return;
			}
			try
			{
				// Declared in the patch table.
				bool ok = PatchTable.Declare(harmony.Id, typeof(CharacterContainer), "GenerateCharacter", null,
					PatchKind.Prefix, typeof(NewGameAutopilot), nameof(RollPrefix));
				ok &= PatchTable.Declare(harmony.Id, typeof(CharacterContainer), "GenerateCharacter", null,
					PatchKind.Finalizer, typeof(NewGameAutopilot), nameof(RollFinalizer));
				ok &= PatchTable.Declare(harmony.Id, typeof(MinionStartingStats), "GenerateTraits", null,
					PatchKind.Transpiler, typeof(NewGameAutopilot), nameof(TraitsTranspiler), PatchFlags.IlSensitive);
				if (ok)
				{
					FrameworkLog.Info("autopilot: the crew roll is seeded from " + seed + ".");
				}
				else
				{
					FrameworkLog.Warn("autopilot: could not seed the crew roll, so the crew stays unseeded (patch table MISSING).");
				}
			}
			catch (System.Exception e)
			{
				FrameworkLog.Warn("autopilot: could not seed the crew roll, so the crew stays unseeded: " + e);
			}
		}

		/// <summary>The streams a roll replaced, put back by <see cref="RollFinalizer"/>.</summary>
		private struct RollState
		{
			internal bool Seeded;
			internal UnityEngine.Random.State Unity;
			internal object Util;
		}

		private static void RollPrefix(out RollState __state)
		{
			__state = default(RollState);
			int baseSeed;
			if (!int.TryParse(seed, out baseSeed))
			{
				return;
			}
			int s = unchecked(baseSeed * 7919 + 104729 * ++crewRolls);
			__state.Seeded = true;
			__state.Unity = UnityEngine.Random.state;
			__state.Util = UtilRandom.GetValue(null);
			UnityEngine.Random.InitState(s);
			UtilRandom.SetValue(null, new KRandom(unchecked(s ^ 0x5bd1e995)));
			inRoll = true;
		}

		private static void RollFinalizer(RollState __state)
		{
			if (!__state.Seeded)
			{
				return;
			}
			inRoll = false;
			UnityEngine.Random.state = __state.Unity;
			UtilRandom.SetValue(null, __state.Util);
		}

		/// <summary>The trait roll's own <c>new KRandom()</c>, drawn from the seeded UnityEngine.Random
		/// while a seeded roll runs, and the clock's as before outside one.</summary>
		public static KRandom TraitRandom()
		{
			return inRoll ? new KRandom(UnityEngine.Random.Range(1, int.MaxValue)) : new KRandom();
		}

		/// <summary>True only inside a seeded <c>GenerateCharacter</c>.</summary>
		private static bool inRoll;

		private static System.Collections.Generic.IEnumerable<CodeInstruction> TraitsTranspiler(
			System.Collections.Generic.IEnumerable<CodeInstruction> instructions)
		{
			System.Reflection.ConstructorInfo ctor = AccessTools.Constructor(typeof(KRandom), System.Type.EmptyTypes);
			System.Reflection.MethodInfo swap = AccessTools.Method(typeof(NewGameAutopilot), nameof(TraitRandom));
			int swapped = 0;
			foreach (CodeInstruction ins in instructions)
			{
				if (ins.opcode == System.Reflection.Emit.OpCodes.Newobj && Equals(ins.operand, ctor))
				{
					var call = new CodeInstruction(System.Reflection.Emit.OpCodes.Call, swap);
					call.labels.AddRange(ins.labels);
					call.blocks.AddRange(ins.blocks);
					swapped++;
					yield return call;
					continue;
				}
				yield return ins;
			}
			if (swapped != 1)
			{
				FrameworkLog.Warn("autopilot: MinionStartingStats.GenerateTraits has " + swapped
					+ " new KRandom() calls, not 1; its trait roll is seeded only where they were swapped.");
			}
		}

		/// <summary>
		/// Dismisses the opening cutscene. It pauses the game and puts a dialog over the whole
		/// screen, so a run that stops here has driven the entire new-game flow and then shown
		/// nothing of the colony it made.
		/// </summary>
		private static void IntroPostfix(WattsonMessage __instance)
		{
			if (string.IsNullOrEmpty(wanted) || __instance == null)
			{
				return;
			}
			__instance.StartCoroutine(Dismiss(__instance));
		}

		private static IEnumerator Dismiss(WattsonMessage intro)
		{
			yield return new WaitForSecondsRealtime(3f);
			if (intro == null)
			{
				yield break;
			}
			FrameworkLog.Info("autopilot: dismissing the opening message.");
			intro.Deactivate();
			if (SpeedControlScreen.Instance != null)
			{
				SpeedControlScreen.Instance.Unpause(false);
			}
		}

		private static void MenuPostfix(MainMenu __instance)
		{
			if (__instance != null && !string.IsNullOrEmpty(wanted))
			{
				__instance.StartCoroutine(Drive(__instance));
			}
		}

		/// <summary>
		/// Walks the flow. Each step waits for its screen to exist rather than for a fixed delay,
		/// because a screen that has not spawned yet and a screen that will never spawn look the
		/// same to a timer.
		/// </summary>
		private static IEnumerator Drive(MainMenu menu)
		{
			yield return new WaitForSeconds(2f);
			FrameworkLog.Info("autopilot: starting a new game.");
			Traverse.Create(menu).Method("NewGame").GetValue();

			ModeSelectScreen mode = null;
			for (int i = 0; i < 600 && mode == null; i++)
			{
				mode = Object.FindFirstObjectByType<ModeSelectScreen>();
				yield return null;
			}
			if (mode == null)
			{
				FrameworkLog.Warn("autopilot: no GAME MODE screen appeared; stopping.");
				yield break;
			}
			yield return new WaitForSeconds(0.5f);
			if (!PlaystyleRegistry.Choose(mode, wanted))
			{
				if (wanted != "Survival")
				{
					FrameworkLog.Warn("autopilot: no playstyle '" + wanted + "' on the GAME MODE"
						+ " screen; stopping.");
					yield break;
				}
				var survival = Traverse.Create(mode).Field("survivalButton").GetValue<MultiToggle>();
				if (survival == null || survival.onClick == null)
				{
					FrameworkLog.Warn("autopilot: no vanilla Survival button handler; stopping.");
					yield break;
				}
				FrameworkLog.Info("autopilot: pressing vanilla Survival on the GAME MODE screen.");
				survival.onClick();

				ClusterCategorySelectionScreen category = null;
				WorldSelectScreen nextWorld = null;
				for (int i = 0; i < 600 && category == null && nextWorld == null; i++)
				{
					category = Object.FindFirstObjectByType<ClusterCategorySelectionScreen>();
					nextWorld = Object.FindFirstObjectByType<WorldSelectScreen>();
					yield return null;
				}
				if (category != null)
				{
					bool classic = DlcManager.IsExpansion1Active();
					var option = classic ? category.classicStyle : category.vanillaStyle;
					if (option == null || option.button == null || option.button.onClick == null)
					{
						FrameworkLog.Warn("autopilot: no base-game/classic category button handler; stopping.");
						yield break;
					}
					FrameworkLog.Info("autopilot: pressing " + (classic ? "classic" : "base-game")
						+ " on the cluster category screen.");
					option.button.onClick();
				}
				else if (nextWorld == null)
				{
					FrameworkLog.Warn("autopilot: no cluster category or world screen appeared; stopping.");
					yield break;
				}
				else
				{
					FrameworkLog.Info("autopilot: vanilla Survival reached the world screen directly.");
				}
			}
			FrameworkLog.Info("autopilot: chose playstyle '" + wanted + "'.");

			// A registered playstyle lands on the framework's WorldSelectScreen; vanilla Survival lands
			// on Klei's own destination screen (ClusterCategorySelectionScreen.OnClickOption navigates
			// forward to ColonyDestinationSelectScreen), so wait for whichever of the two spawns.
			WorldSelectScreen world = null;
			ColonyDestinationSelectScreen destination = null;
			for (int i = 0; i < 600 && world == null && destination == null; i++)
			{
				world = Object.FindFirstObjectByType<WorldSelectScreen>();
				if (world == null)
				{
					destination = Object.FindFirstObjectByType<ColonyDestinationSelectScreen>();
				}
				yield return null;
			}
			if (world == null && destination == null)
			{
				FrameworkLog.Warn("autopilot: no world or destination screen appeared; stopping.");
				yield break;
			}
			yield return new WaitForSeconds(1f);
			// The world screen rolls a fresh seed as it spawns, so two runs that must generate the
			// same world (an A/B across a sim or mod change) pin it here, after that roll and
			// before the launch reads it.
			if (!string.IsNullOrEmpty(seed))
			{
				CustomGameSettings.Instance.SetQualitySetting(CustomGameSettingConfigs.WorldgenSeed,
					seed);
			}
			FrameworkLog.Info("autopilot: launching "
				+ CustomGameSettings.Instance.GetCurrentQualitySetting(
					CustomGameSettingConfigs.ClusterLayout).id
				+ " with seed " + CustomGameSettings.Instance.GetCurrentWorldgenSeed() + ".");
			if (world != null)
			{
				world.Launch();
			}
			else
			{
				// The LAUNCH button (ColonyDestinationSelectScreen wires it to LaunchClicked);
				// SignalClick runs the same onClick a mouse press does.
				var launch = Traverse.Create(destination).Field("launchButton").GetValue<KButton>();
				if (launch == null)
				{
					FrameworkLog.Warn("autopilot: no LAUNCH button on the destination screen; stopping.");
					yield break;
				}
				launch.SignalClick(KKeyCode.Mouse0);
			}

			// AND THAT IS WHERE THIS COROUTINE DIES, on purpose.
			//
			// Launching leaves the front end: worldgen runs, the backend scene loads, and the
			// MainMenu this coroutine is hosted on is destroyed with the rest of it. A Unity
			// coroutine belongs to its MonoBehaviour, so everything after this point stops
			// running -- silently, with no exception and no log line, which is exactly how the
			// first version of this appeared to "hang" at the duplicant screen it was waiting
			// for. The rest of the flow is driven by MinionSpawnPostfix instead, which is a
			// patch and therefore outlives any scene.
		}

		/// <summary>
		/// Presses EMBARK. Hung off the duplicant screen's own spawn rather than off a timer in
		/// <see cref="Drive"/>, because by the time this screen exists the object that was
		/// driving the flow has been destroyed along with the main menu.
		/// </summary>
		private static void MinionSpawnPostfix(MinionSelectScreen __instance)
		{
			if (string.IsNullOrEmpty(wanted) || embarked || __instance == null)
			{
				return;
			}
			embarked = true;
			FrameworkLog.Info("autopilot: duplicant screen is up.");
			__instance.StartCoroutine(Embark(__instance));
		}

		/// <summary>
		/// Presses EMBARK after a short REAL-TIME pause.
		///
		/// <b>NOT ON THE GAME CLOCK.</b> The first version scheduled this through
		/// <c>GameScheduler</c>, which advances with the simulation -- and the simulation is
		/// paused behind the duplicant screen, so the delay never elapsed and the autopilot sat
		/// there looking exactly like a hang. Anything that has to happen while the game is
		/// stopped has to be measured in unscaled time.
		/// </summary>
		private static IEnumerator Embark(MinionSelectScreen screen)
		{
			// Long enough for the screen to finish generating its three candidates; OnProceed
			// reads them.
			yield return new WaitForSecondsRealtime(2f);
			if (screen == null)
			{
				yield break;
			}
			FrameworkLog.Info("autopilot: embarking with the default crew.");
			LogCrew(screen);
			Traverse.Create(screen).Method("OnProceed").GetValue();
		}

		/// <summary>One line per duplicant embarked: name, model and traits, so a run's
		/// oxygen draw can be read against the crew that drew it (Mouth Breather is a third more for three).</summary>
		private static void LogCrew(MinionSelectScreen screen)
		{
			try
			{
				var containers = Traverse.Create(screen).Field("containers")
					.GetValue<System.Collections.Generic.List<ITelepadDeliverableContainer>>();
				if (containers == null)
				{
					FrameworkLog.Warn("autopilot: crew: no containers to read.");
					return;
				}
				foreach (ITelepadDeliverableContainer c in containers)
				{
					MinionStartingStats stats = (c as CharacterContainer)?.Stats;
					if (stats == null)
					{
						continue;
					}
					var traits = new System.Collections.Generic.List<string>();
					foreach (Klei.AI.Trait t in stats.Traits)
					{
						if (t != null)
						{
							traits.Add(t.Id);
						}
					}
					FrameworkLog.Info("autopilot: crew: " + stats.Name + " (" + stats.personality.model + ", seed "
						+ (seed ?? "none") + "): traits " + string.Join(",", traits.ToArray())
						+ (stats.congenitaltrait != null ? "; congenital " + stats.congenitaltrait.Id : ""));
					string banned = string.Equals(allowTraits, "all", System.StringComparison.OrdinalIgnoreCase)
						? null : BannedTraitOf(stats);
					if (banned != null)
					{
						FrameworkLog.Warn("autopilot: crew: " + stats.Name + " still carries the banned trait " + banned
							+ " after Klei's 20 rerolls; this run's gas numbers are not a standard crew's.");
					}
				}
			}
			catch (System.Exception e)
			{
				FrameworkLog.Warn("autopilot: crew: could not read the crew: " + e.Message);
			}
		}
	}
}
