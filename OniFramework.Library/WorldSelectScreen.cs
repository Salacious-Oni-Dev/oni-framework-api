using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Klei.CustomSettings;
using ProcGen;
using UnityEngine;
using UnityEngine.UI;

namespace OniFramework
{
	/// <summary>
	/// The screen a <see cref="Playstyle"/> gets instead of Klei's CHOOSE A DESTINATION.
	///
	/// <b>IT IS A SEPARATE SCREEN, NOT KLEI'S RETUNED.</b> The flow is intercepted before Klei's
	/// screen exists: <c>NewGameFlow.ActivateCurrentScreen</c> is stopped, the prefab it was about
	/// to raise is instantiated DORMANT, Klei's <c>ColonyDestinationSelectScreen</c> component is
	/// destroyed before a single one of its methods has run, and this class is put in its place.
	/// What survives is the art and the panels -- the modal, the world carousel, the buttons, the
	/// settings overlay -- which is the whole reason to start from the prefab rather than author a
	/// screen from nothing. What does not survive is Klei's logic, so this class owns every
	/// decision the screen makes.
	///
	/// <b>WHY DORMANT MATTERS TWICE.</b> A GameObject instantiated under an inactive parent is
	/// inactive in the hierarchy, so Unity runs no <c>Awake</c> and Klei's component never wakes
	/// to wire itself. It also means the clone's <c>KBatchedAnimCanvasRenderer</c>s never register,
	/// which is what keeps them from destroying the materials on the prefab they came from --
	/// the same pitfall documented on <see cref="PlaystyleRegistry"/>, avoided here by construction
	/// rather than by repair.
	///
	/// <b>WHAT IS DROPPED, AND WHY IT IS HIDDEN RATHER THAN DELETED.</b> The tab bar goes, along
	/// with story traits, DLC scrambling and the second game-settings tab: none of them mean
	/// anything for a world that is not an asteroid in a belt. The selected-world trait column is
	/// switched OFF rather than destroyed, for two reasons. Klei's own
	/// <c>AsteroidDescriptorPanel.RefreshAsteroidLines</c> dereferences it unconditionally, so
	/// deleting it would break the world list that IS wanted; and world traits are expected back
	/// later as per-planet modifiers, at which point the panel is already there to be switched on.
	/// </summary>
	public class WorldSelectScreen : NewGameFlowScreen
	{
		internal Playstyle playstyle;

		internal DestinationSelectPanel map;
		internal NewGameSettingsPanel settingsPanel;
		internal GameObject settingsContainer;
		internal AsteroidDescriptorPanel worldProperties;
		internal AsteroidDescriptorPanel selectedWorldProperties;

		internal KButton backButton;
		internal KButton customizeButton;
		internal KButton launchButton;
		internal KButton shuffleButton;
		internal KInputTextField coordinate;

		internal LocText titleLabel;
		internal StartingLoadoutPanel loadoutPanel;
		internal RectTransform detailsHeader;
		internal GameObject storyTraitCountLabel;
		internal LocText worldListHeaderLabel;

		private KRandom random;
		private bool editingCoordinate;
		private bool wired;

		protected override void OnPrefabInit()
		{
			base.OnPrefabInit();
			random = new KRandom();
		}

		protected override void OnSpawn()
		{
			base.OnSpawn();
			if (playstyle == null)
			{
				FrameworkLog.Error("WorldSelectScreen spawned with no playstyle; leaving it as it"
					+ " was built.");
				return;
			}
			Wire();
			ApplyWording();
			SelectAWorldInThisCategory();
			SilenceStoryTraits();
			Shuffle();
			Refresh();
			CustomGameSettings.Instance.OnQualitySettingChanged += QualitySettingChanged;
			if (coordinate != null)
			{
				coordinate.text = CustomGameSettings.Instance.GetSettingsCoordinate();
			}
		}

		protected override void OnCleanUp()
		{
			if (CustomGameSettings.Instance != null)
			{
				CustomGameSettings.Instance.OnQualitySettingChanged -= QualitySettingChanged;
			}
			if (settingsPanel != null)
			{
				settingsPanel.Uninit();
			}
			if (map != null)
			{
				map.Uninit();
			}
			base.OnCleanUp();
		}

		/// <summary>
		/// Everything that has to happen once. <see cref="OnSpawn"/> can run more than once across
		/// a screen's life, and initialising the carousel or the settings list twice would build
		/// every row twice.
		/// </summary>
		private void Wire()
		{
			if (wired)
			{
				return;
			}
			wired = true;

			if (settingsPanel != null)
			{
				settingsPanel.Init();
				settingsPanel.SetCloseAction(CloseSettings);
			}
			if (map != null)
			{
				map.Init();
				map.OnAsteroidClicked += WorldClicked;
			}
			if (backButton != null)
			{
				backButton.onClick += Back;
			}
			if (customizeButton != null)
			{
				customizeButton.onClick += OpenSettings;
			}
			if (launchButton != null)
			{
				launchButton.onClick += Launch;
			}
			if (shuffleButton != null)
			{
				shuffleButton.onClick += Shuffle;
			}
			if (coordinate != null)
			{
				KInputTextField field = coordinate;
				field.onFocus = (System.Action)Delegate.Combine(field.onFocus,
					(System.Action)delegate { editingCoordinate = true; });
				coordinate.onEndEdit.AddListener(CoordinateEditFinished);
			}
		}

		/// <summary>
		/// Puts the playstyle's own words on the screen. Nothing here knows what a planet is; the
		/// playstyle does.
		/// </summary>
		private void ApplyWording()
		{
			if (titleLabel != null && !string.IsNullOrEmpty(playstyle.ScreenTitle))
			{
				titleLabel.SetText(playstyle.ScreenTitle);
			}
			if (detailsHeader != null && !string.IsNullOrEmpty(playstyle.DetailsHeader))
			{
				LocText label = detailsHeader.GetComponentInChildren<LocText>(includeInactive: true);
				if (label != null)
				{
					label.SetText(playstyle.DetailsHeader);
				}
			}
			if (worldListHeaderLabel != null && !string.IsNullOrEmpty(playstyle.WorldListHeader))
			{
				worldListHeaderLabel.SetText(playstyle.WorldListHeader);
			}
		}

		/// <summary>
		/// The cluster setting survives from whatever was played last, and that is very likely a
		/// cluster in a category this playstyle does not show. Left alone, the carousel would be
		/// asked for a cluster it is not displaying. Klei's screen recovers from that in a catch;
		/// this asks the question up front instead.
		/// </summary>
		private void SelectAWorldInThisCategory()
		{
			if (map == null)
			{
				return;
			}
			string current = CustomGameSettings.Instance
				.GetCurrentQualitySetting(CustomGameSettingConfigs.ClusterLayout).id;
			ClusterLayout layout = SettingsCache.clusterLayouts.GetClusterData(current);
			if (layout != null && (int)layout.clusterCategory == playstyle.ClusterCategory)
			{
				return;
			}
			string fallback = map.GetDefaultAsteroid();
			if (string.IsNullOrEmpty(fallback))
			{
				FrameworkLog.Error("playstyle '" + playstyle.Id + "': no cluster declares category "
					+ playstyle.ClusterCategory + ", so its world screen has nothing to offer."
					+ " Check the cluster YAML's clusterCategory against the playstyle's.");
				return;
			}
			CustomGameSettings.Instance.SetQualitySetting(CustomGameSettingConfigs.ClusterLayout,
				fallback);
		}

		/// <summary>
		/// Turns story traits off, when the cluster says it has none.
		///
		/// Klei's screen is what normally SETS the story settings -- it rolls five at random on
		/// spawn -- so a screen that does not do that leaves whatever the last game chose still
		/// switched on. <c>ProcGenGame.Cluster</c> honours <c>disableStoryTraits</c> when it
		/// builds the world, so the traits would not be placed; but they are still ON in the
		/// settings, still in the coordinate, and still listed on the planet's own tooltip. This
		/// makes the screen agree with the world it is about to generate.
		/// </summary>
		private void SilenceStoryTraits()
		{
			ClusterLayout layout = CustomGameSettings.Instance.GetCurrentClusterLayout();
			if (layout != null && layout.disableStoryTraits)
			{
				CustomGameSettings.Instance.DisableAllStories();
			}
			if (storyTraitCountLabel != null)
			{
				storyTraitCountLabel.SetActive(value: false);
			}
		}

		// ------------------------------------------------------------------------------ the seed

		/// <summary>
		/// Rolls a new world seed, unless the cluster pins one. Same rule as Klei's screen, which
		/// is the one place a cluster author can say "this layout is not random".
		/// </summary>
		private void Shuffle()
		{
			ClusterLayout layout = CustomGameSettings.Instance.GetCurrentClusterLayout();
			int seed = random.Next();
			if (layout != null && layout.fixedCoordinate != -1)
			{
				seed = layout.fixedCoordinate;
			}
			if (settingsPanel != null)
			{
				settingsPanel.SetSetting(CustomGameSettingConfigs.WorldgenSeed, seed.ToString());
			}
			else
			{
				CustomGameSettings.Instance.SetQualitySetting(CustomGameSettingConfigs.WorldgenSeed,
					seed.ToString());
			}
		}

		private void CoordinateEditFinished(string text)
		{
			CoordinateChanged(text);
			editingCoordinate = false;
			coordinate.text = CustomGameSettings.Instance.GetSettingsCoordinate();
		}

		/// <summary>
		/// A pasted coordinate names a cluster by its prefix and carries the seed and the settings
		/// code. Kept because it is how one player hands another the exact world they played, and
		/// it costs nothing that the settings panel does not already implement.
		/// </summary>
		private void CoordinateChanged(string text)
		{
			string[] parts = CustomGameSettings.ParseSettingCoordinate(text);
			if (parts.Length < 4 || parts.Length > 6 || !int.TryParse(parts[2], out var _))
			{
				return;
			}
			ClusterLayout named = null;
			foreach (string clusterName in SettingsCache.GetClusterNames())
			{
				ClusterLayout data = SettingsCache.clusterLayouts.GetClusterData(clusterName);
				if (data != null && data.coordinatePrefix == parts[1]
					&& (int)data.clusterCategory == playstyle.ClusterCategory)
				{
					named = data;
				}
			}
			if (named != null)
			{
				settingsPanel.SetSetting(CustomGameSettingConfigs.ClusterLayout, named.filePath);
			}
			settingsPanel.SetSetting(CustomGameSettingConfigs.WorldgenSeed, parts[2]);
			settingsPanel.ConsumeSettingsCode(parts[3]);
			settingsPanel.ConsumeStoryTraitsCode((parts.Length >= 5) ? parts[4] : "0");
			settingsPanel.ConsumeMixingSettingsCode((parts.Length >= 6) ? parts[5] : "0");
		}

		// --------------------------------------------------------------------------- the display

		private void QualitySettingChanged(SettingConfig config, SettingLevel level)
		{
			if (this == null || detailsHeader.IsNullOrDestroyed())
			{
				return;
			}
			if (!editingCoordinate && coordinate != null && !coordinate.IsNullOrDestroyed())
			{
				coordinate.text = CustomGameSettings.Instance.GetSettingsCoordinate();
			}
			Refresh();
		}

		/// <summary>
		/// Redraws the world list and the cluster's name and difficulty for whatever cluster and
		/// seed the settings currently hold.
		/// </summary>
		public void Refresh()
		{
			if (map == null || worldProperties == null)
			{
				return;
			}
			string cluster = CustomGameSettings.Instance
				.GetCurrentQualitySetting(CustomGameSettingConfigs.ClusterLayout).id;
			int seed;
			int.TryParse(CustomGameSettings.Instance
				.GetCurrentQualitySetting(CustomGameSettingConfigs.WorldgenSeed).id, out seed);

			ColonyDestinationAsteroidBeltData belt;
			try
			{
				belt = map.SelectCluster(cluster, seed);
			}
			catch (Exception e)
			{
				FrameworkLog.Warn("playstyle '" + playstyle.Id + "': could not select cluster '"
					+ cluster + "' (" + e.Message + "); falling back to the first one this"
					+ " playstyle shows.");
				string fallback = map.GetDefaultAsteroid();
				if (string.IsNullOrEmpty(fallback))
				{
					return;
				}
				CustomGameSettings.Instance.SetQualitySetting(
					CustomGameSettingConfigs.ClusterLayout, fallback);
				belt = map.SelectCluster(fallback, seed);
			}

			worldProperties.EnableClusterLocationLabels(enable: true);
			worldProperties.RefreshAsteroidLines(belt, selectedWorldProperties, new List<string>());
			worldProperties.EnableClusterDetails(setActive: true);
			worldProperties.SetClusterDetailLabels(belt);

			// The nearby and distant rows are emptied and hidden every refresh, not once at build
			// time: RefreshAsteroidLines re-enables all three containers through
			// EnableClusterLocationLabels and repopulates them, so anything hidden earlier comes
			// straight back. A playstyle world stands alone for now; when a cluster here really
			// does carry more than one, this is the line to revisit.
			HideEmptyWorldGroups();
			HideWorldTraitRows();
			ShowLoadout(belt);
			ApplyWording();
		}

		/// <summary>
		/// Draws what the player will land with, for whichever world this cluster starts on.
		///
		/// Redrawn on every refresh rather than once, because the cluster and therefore the
		/// starting world can change under this screen -- a different planet, a pasted coordinate,
		/// a settings change that reselects a layout. A world with no declared loadout leaves the
		/// column switched off, which is what any world that is not a planet of ours will do.
		/// </summary>
		private void ShowLoadout(ColonyDestinationAsteroidBeltData belt)
		{
			if (loadoutPanel == null || belt == null)
			{
				return;
			}
			ProcGen.World start = belt.GetStartWorld;
			loadoutPanel.Show(StartingLoadouts.For(start), start);
		}

		/// <summary>
		/// Takes the trait icons and the "No Traits" label off every world row, and the tooltip
		/// that explains them with it.
		///
		/// A world here declares <c>disableWorldTraits</c>, so the icons are already empty and the
		/// row would read "No Traits" -- which is an answer to a question this screen is not
		/// asking. Done per refresh for the same reason the location groups are: Klei's
		/// <c>RefreshAsteroidLines</c> destroys and respawns every row.
		/// </summary>
		private void HideWorldTraitRows()
		{
			GameObject container = Traverse.Create(worldProperties)
				.Field("startingAsteroidRowContainer").GetValue<GameObject>();
			if (container == null)
			{
				return;
			}
			foreach (Transform line in container.transform)
			{
				HierarchyReferences refs = line.GetComponent<HierarchyReferences>();
				if (refs != null)
				{
					RectTransform row = refs.TryGetReference<RectTransform>("TraitsRow");
					LocText label = refs.TryGetReference<LocText>("TraitLabel");
					if (row != null)
					{
						row.gameObject.SetActive(value: false);
					}
					if (label != null)
					{
						label.gameObject.SetActive(value: false);
					}
				}
				ToolTip tip = line.GetComponent<ToolTip>();
				if (tip != null)
				{
					tip.enabled = false;
				}
			}
		}

		private void HideEmptyWorldGroups()
		{
			Traverse t = Traverse.Create(worldProperties);
			HideGroup(t, "nearbyAsteroidRowContainer");
			HideGroup(t, "distantAsteroidRowContainer");
		}

		private static void HideGroup(Traverse panel, string field)
		{
			GameObject container = panel.Field(field).GetValue<GameObject>();
			if (container != null && container.transform.parent != null)
			{
				container.transform.parent.gameObject.SetActive(value: false);
			}
		}

		// --------------------------------------------------------------------------- the buttons

		private void OpenSettings()
		{
			if (settingsContainer != null)
			{
				settingsContainer.SetActive(value: true);
			}
		}

		private void CloseSettings()
		{
			if (settingsContainer != null)
			{
				settingsContainer.SetActive(value: false);
			}
		}

		private void Back()
		{
			NavigateBackward();
		}

		/// <summary>Presses Start Game. Internal so the autopilot can press it too.</summary>
		internal void Launch()
		{
			CustomGameSettings.Instance.RemoveInvalidMixingSettings();
			NavigateForward();
		}

		private void WorldClicked(ColonyDestinationAsteroidBeltData belt)
		{
			settingsPanel.SetSetting(CustomGameSettingConfigs.ClusterLayout, belt.beltPath);
			Shuffle();
		}
	}

	/// <summary>
	/// Builds <see cref="WorldSelectScreen"/> out of Klei's destination-screen prefab and puts it
	/// into the new-game flow in that screen's place. Separate from the screen itself because
	/// none of it is screen behaviour: it is the surgery that produces one.
	/// </summary>
	public static class WorldSelectScreenBuilder
	{
		private static bool installed;
		private static MethodInfo flowNext;
		private static MethodInfo flowPrevious;

		/// <summary>
		/// Patches the new-game flow. Idempotent; <see cref="PlaystyleRegistry.Install"/> calls it,
		/// so a mod that registers a playstyle gets this with it.
		/// </summary>
		public static void Install(Harmony harmony)
		{
			if (installed)
			{
				return;
			}
			installed = true;
			flowNext = AccessTools.Method(typeof(NewGameFlow), "Next");
			flowPrevious = AccessTools.Method(typeof(NewGameFlow), "Previous");
			// Declared in the patch table.
			PatchTable.Declare(harmony.Id, typeof(NewGameFlow), "ActivateCurrentScreen", null,
				PatchKind.Prefix, typeof(WorldSelectScreenBuilder), "ActivateCurrentScreenPrefix");
		}

		/// <summary>
		/// Stops the flow from raising Klei's destination screen while a playstyle is active, and
		/// raises ours instead. Every other screen, and every game with no playstyle chosen, falls
		/// through untouched.
		/// </summary>
		private static bool ActivateCurrentScreenPrefix(NewGameFlow __instance)
		{
			Playstyle playstyle = PlaystyleRegistry.Active;
			if (playstyle == null || __instance == null)
			{
				return true;
			}
			Traverse flow = Traverse.Create(__instance);
			int index = flow.Field("currentScreenIndex").GetValue<int>();
			List<NewGameFlowScreen> screens = __instance.newGameFlowScreens;
			if (screens == null || index < 0 || index >= screens.Count || screens[index] == null)
			{
				return true;
			}
			if (screens[index].GetComponent<ColonyDestinationSelectScreen>() == null)
			{
				return true;
			}

			GameObject parent = (__instance.transform.parent != null)
				? __instance.transform.parent.gameObject
				: __instance.gameObject;
			WorldSelectScreen screen = Build(screens[index].gameObject, parent, playstyle);
			if (screen == null)
			{
				FrameworkLog.Error("playstyle '" + playstyle.Id + "': could not build its world"
					+ " screen, so the game's own destination screen is being shown instead.");
				return true;
			}

			screen.OnNavigateForward +=
				(System.Action)Delegate.CreateDelegate(typeof(System.Action), __instance, flowNext);
			screen.OnNavigateBackward +=
				(System.Action)Delegate.CreateDelegate(typeof(System.Action), __instance, flowPrevious);
			if (!screen.IsActive() && !screen.activateOnSpawn)
			{
				screen.Activate();
			}
			flow.Field("currentScreen").SetValue(screen);
			return false;
		}

		/// <summary>
		/// The surgery. Instantiates Klei's prefab dormant, takes the references off its component,
		/// destroys that component before it has run, strips the sections a playstyle world has no
		/// use for, and hands back our own screen on the result.
		/// </summary>
		private static WorldSelectScreen Build(GameObject prefab, GameObject parent,
			Playstyle playstyle)
		{
			if (prefab == null || parent == null)
			{
				return null;
			}

			// The holder is inactive, so the clone is inactive in the hierarchy and Unity runs no
			// Awake on it. Klei's screen therefore never wakes, and the clone's anim renderers
			// never register -- which is what stops them destroying the prefab's own materials.
			GameObject holder = new GameObject("PlaystyleWorldScreenSurgery");
			holder.transform.SetParent(parent.transform, worldPositionStays: false);
			holder.SetActive(value: false);

			GameObject go = UnityEngine.Object.Instantiate(prefab, holder.transform,
				worldPositionStays: false);
			go.name = "PlaystyleWorldSelectScreen";

			ColonyDestinationSelectScreen klei = go.GetComponent<ColonyDestinationSelectScreen>();
			if (klei == null)
			{
				UnityEngine.Object.Destroy(holder);
				return null;
			}
			Traverse t = Traverse.Create(klei);

			GameObject settingsContainer = t.Field("customSettings").GetValue<GameObject>();
			NewGameSettingsPanel settingsPanel =
				t.Field("newGameSettingsPanel").GetValue<NewGameSettingsPanel>();
			AsteroidDescriptorPanel worldProperties =
				t.Field("destinationProperties").GetValue<AsteroidDescriptorPanel>();
			AsteroidDescriptorPanel selectedWorldProperties =
				t.Field("selectedLocationProperties").GetValue<AsteroidDescriptorPanel>();
			KButton backButton = t.Field("backButton").GetValue<KButton>();
			KButton customizeButton = t.Field("customizeButton").GetValue<KButton>();
			KButton launchButton = t.Field("launchButton").GetValue<KButton>();
			KButton shuffleButton = t.Field("shuffleButton").GetValue<KButton>();
			KButton storyShuffleButton = t.Field("storyTraitShuffleButton").GetValue<KButton>();
			KInputTextField coordinate = t.Field("coordinate").GetValue<KInputTextField>();
			RectTransform detailsHeader = t.Field("destinationDetailsHeader").GetValue<RectTransform>();
			RectTransform detailsParent =
				t.Field("destinationDetailsParent_Asteroid").GetValue<RectTransform>();
			RectTransform storyInfoPanel = t.Field("storyInfoPanel").GetValue<RectTransform>();
			RectTransform mixingSettingsPanel =
				t.Field("mixingSettingsPanel").GetValue<RectTransform>();
			RectTransform gameSettingsPanel = t.Field("gameSettingsPanel").GetValue<RectTransform>();
			MultiToggle[] menuTabs = t.Field("menuTabs").GetValue<MultiToggle[]>();
			LocText storyCountLabel =
				t.Field("storyTraitsDestinationDetailsLabel").GetValue<LocText>();

			// Before this line Klei owns the screen; after it, nothing of Klei's runs on it. It is
			// DestroyImmediate rather than Destroy because a deferred destroy would leave the
			// component alive through the frame in which we activate the object, and it would wake.
			UnityEngine.Object.DestroyImmediate(klei);

			Strip(storyInfoPanel);
			Strip(mixingSettingsPanel);
			Strip(gameSettingsPanel);
			Strip(storyShuffleButton);
			if (menuTabs != null)
			{
				for (int i = 0; i < menuTabs.Length; i++)
				{
					Strip(menuTabs[i]);
				}
			}

			// Switched off, not destroyed: RefreshAsteroidLines dereferences this panel every time
			// it redraws the world list, so deleting it would take the list with it. See the
			// class summary. The SECTION is what gets switched off rather than the panel itself,
			// because the section is what carries the "Immediate Surroundings" heading and the
			// frame around it -- hiding only the panel leaves an empty titled box on screen.
			StartingLoadoutPanel loadout = null;
			if (selectedWorldProperties != null)
			{
				Transform section = go.transform.Find(
					"Layout/DestinationInfo/Content/InfoColumn/Horiz/Section - SelectedAsteroidDetails");
				if (section != null)
				{
					AsteroidDescriptorPanel absorber;
					loadout = StartingLoadoutPanel.TakeOver(section, selectedWorldProperties,
						out absorber);
					if (loadout != null)
					{
						// From here the screen's "selected world details" panel is the copy, which
						// exists only to swallow what Klei's refresh insists on writing. The
						// section the player sees belongs to the loadout.
						selectedWorldProperties = absorber;
					}
					else
					{
						section.gameObject.SetActive(value: false);
					}
				}
				else
				{
					selectedWorldProperties.gameObject.SetActive(value: false);
					FrameworkLog.Warn("playstyle: could not find the selected-world section by"
						+ " path, so only its inner panel was hidden.");
				}
			}

			// The details header is normally re-parented between tabs. With no tabs it needs
			// putting where the world list is, once.
			if (detailsHeader != null && detailsParent != null)
			{
				detailsHeader.SetParent(detailsParent);
				detailsHeader.SetAsFirstSibling();
			}

			WorldSelectScreen screen = go.AddComponent<WorldSelectScreen>();
			screen.playstyle = playstyle;
			screen.map = go.GetComponent<DestinationSelectPanel>();
			screen.settingsPanel = settingsPanel;
			screen.settingsContainer = settingsContainer;
			screen.worldProperties = worldProperties;
			screen.selectedWorldProperties = selectedWorldProperties;
			screen.loadoutPanel = loadout;
			screen.backButton = backButton;
			screen.customizeButton = customizeButton;
			screen.launchButton = launchButton;
			screen.shuffleButton = shuffleButton;
			screen.coordinate = coordinate;
			screen.detailsHeader = detailsHeader;
			screen.storyTraitCountLabel =
				(storyCountLabel != null) ? storyCountLabel.gameObject : null;
			screen.titleLabel = FindTitle(go);
			screen.worldListHeaderLabel = FindWorldListHeader(worldProperties);

			go.transform.SetParent(parent.transform, worldPositionStays: false);
			UnityEngine.Object.Destroy(holder);
			go.SetActive(value: true);

			FrameworkLog.Info("playstyle '" + playstyle.Id + "': built its own world screen from"
				+ " the destination prefab.");
			return screen;
		}

		private static void Strip(Component c)
		{
			if (c != null)
			{
				UnityEngine.Object.DestroyImmediate(c.gameObject);
			}
		}

		/// <summary>The modal's title bar label, which carries CHOOSE A DESTINATION.</summary>
		private static LocText FindTitle(GameObject go)
		{
			Transform title = go.transform.Find("Layout/TitleBar/Title");
			if (title != null)
			{
				return title.GetComponent<LocText>();
			}
			FrameworkLog.Warn("playstyle: no Layout/TitleBar/Title on the world screen, so it"
				+ " keeps the game's own title.");
			return null;
		}

		/// <summary>
		/// The "Starting Asteroid" label. It is the first label beside the container the starting
		/// world's row is spawned into, which is a private field on Klei's descriptor panel.
		/// </summary>
		private static LocText FindWorldListHeader(AsteroidDescriptorPanel panel)
		{
			if (panel == null)
			{
				return null;
			}
			GameObject container = Traverse.Create(panel).Field("startingAsteroidRowContainer")
				.GetValue<GameObject>();
			if (container == null || container.transform.parent == null)
			{
				FrameworkLog.Warn("playstyle: could not find the starting-world row container, so"
					+ " its header keeps the game's own wording.");
				return null;
			}
			return container.transform.parent.GetComponentInChildren<LocText>(includeInactive: true);
		}
	}
}
