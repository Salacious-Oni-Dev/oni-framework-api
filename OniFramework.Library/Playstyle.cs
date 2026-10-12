using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Klei.CustomSettings;
using UnityEngine;
using UnityEngine.UI;

namespace OniFramework
{
	/// <summary>
	/// A playstyle a mod adds to the GAME MODE screen, beside SURVIVAL and NO SWEAT.
	///
	/// A playstyle is two things at once: a set of custom-game settings to apply, and a family
	/// of clusters to choose the destination from. Vanilla's two modes only do the first, because
	/// vanilla has exactly one family of clusters per DLC state and a separate screen for picking
	/// between its styles. A mod that adds a whole different KIND of world -- a planet rather
	/// than an asteroid -- wants both halves decided by one click, which is what this is for.
	///
	/// <see cref="ClusterCategory"/> is the interesting field. See
	/// <see cref="PlaystyleRegistry.FirstModdedClusterCategory"/> for why a value the game's own
	/// enum has no name for is safe.
	/// </summary>
	public sealed class Playstyle
	{
		/// <summary>
		/// Stable identity, used in log lines and to refuse a double registration. Not shown to
		/// the player.
		/// </summary>
		public string Id;

		/// <summary>The card's header text. Vanilla's are "SURVIVAL" and "NO SWEAT".</summary>
		public string Title;

		/// <summary>
		/// The sentence shown in the screen's description area while the card is hovered, where
		/// "Select a playstyle..." otherwise sits.
		/// </summary>
		public string Description;

		/// <summary>
		/// The <c>ProcGen.ClusterLayout.ClusterCategory</c> value this playstyle's clusters carry.
		/// Choosing this card writes it to <c>DestinationSelectPanel.ChosenClusterCategorySetting</c>
		/// and skips the ASTEROID STYLE screen, so the destination carousel lists exactly the
		/// clusters whose YAML declares this number and nothing else.
		/// </summary>
		public int ClusterCategory;

		/// <summary>
		/// The card header's idle colour. Klei's two cards share one purple
		/// (<c>0.310, 0.341, 0.384</c>); a different tint is what makes a third card read as a
		/// third thing while it is still wearing cloned art. The hover colour is derived from
		/// this, so only one value has to be chosen.
		/// </summary>
		public Color HeaderColor = new Color(0.36f, 0.26f, 0.24f, 1f);

		/// <summary>
		/// The title on the world screen this playstyle gets instead of Klei's CHOOSE A
		/// DESTINATION. The framework names nothing on that screen itself: a playstyle whose
		/// worlds are planets says planet, one whose worlds are stations says station, and the
		/// shared layer stays out of it.
		/// </summary>
		public string ScreenTitle = STRINGS.UI.FRONTEND.COLONYDESTINATIONSCREEN.TITLE;

		/// <summary>The heading over the coordinate and the world list. Klei's is "Destination Details".</summary>
		public string DetailsHeader = STRINGS.UI.FRONTEND.COLONYDESTINATIONSCREEN.DETAILS;

		/// <summary>The heading over the world you start on. Klei's is "Starting Asteroid".</summary>
		public string WorldListHeader = STRINGS.UI.FRONTEND.COLONYDESTINATIONSCREEN.HEADER_ASTEROID_STARTING;

		/// <summary>
		/// Ids of custom-game settings this playstyle hides, by
		/// <c>Klei.CustomSettings.SettingConfig.id</c> -- for instance <c>"MeteorShowers"</c> on a
		/// world with no starmap above it to rain from. The settings panel builds a row for every
		/// setting whose <c>ShowInUI</c> is true, so this suppresses the row wherever that panel
		/// is built, and only while this playstyle is the active one.
		///
		/// It HIDES rather than changes: the setting keeps whatever value the preset gave it, so
		/// nothing downstream has to cope with a setting that is suddenly absent.
		/// </summary>
		public List<string> HiddenSettings = new List<string>();

		/// <summary>
		/// The nouns the colony-naming screen may use, replacing the game's own list.
		///
		/// ONI's list is written for asteroids and contains the word outright, so a colony on a
		/// planet gets named things like "The Capitulating Asteroid". The adjectives and the name
		/// formats are still Klei's -- only the noun is a claim about what kind of place this is.
		/// Empty leaves the game's list alone.
		/// </summary>
		public List<string> ColonyNouns = new List<string>();

		/// <summary>
		/// What the card does to <c>CustomGameSettings</c> when it is clicked. <b>Leave it null
		/// and survival defaults are applied</b>, which is the deliberate milestone-1 position:
		/// the playstyle is defined by the planet, not yet by a difficulty table, and a real
		/// table can be dropped in here later without the UI or the flow changing at all.
		/// </summary>
		public System.Action ApplySettings;
	}

	/// <summary>
	/// Adds playstyles to ONI's GAME MODE screen and routes the new-game flow around the
	/// ASTEROID STYLE screen when one of them is chosen.
	///
	/// <b>WHY A NEW CLUSTER CATEGORY IS SAFE.</b> <c>ClusterLayout.clusterCategory</c> has
	/// exactly two consumers in the whole game: <c>ClusterCategorySelectionScreen.OnSpawn</c>,
	/// which counts the <c>Special</c> ones to decide whether to show the EVENT button, and
	/// <c>DestinationSelectPanel.UpdateDisplayedClusters</c>, which compares it against
	/// <c>(ClusterLayout.ClusterCategory)ChosenClusterCategorySetting</c>. Both are plain integer
	/// comparisons, the chosen setting is already a bare <c>int</c>, and the value never reaches
	/// a save file. So a category outside the four the enum names is not a hack that happens to
	/// work -- there is no code that could tell the difference.
	///
	/// <b>AND A CLUSTER CAN DECLARE ONE WITH NO PATCH AT ALL.</b> Klei's YAML reader hands enum
	/// scalars to <c>Enum.Parse(type, text, ignoreCase: true)</c>
	/// (<c>YamlDotNet.Serialization.NodeDeserializers.ScalarNodeDeserializer</c>), and
	/// <c>Enum.Parse</c> accepts a numeric string and returns that underlying value whether or
	/// not a member has the name. A cluster file whose <c>clusterCategory</c> is <c>100</c>
	/// therefore loads as category 100.
	///
	/// <b>WHY THE ASTEROID STYLE SCREEN IS SKIPPED IN BOTH DIRECTIONS.</b> That screen exists to
	/// write the category, and a playstyle has already written it, so forwards it has nothing to
	/// ask. Backwards matters more: skip only forwards and the back button from destination
	/// select lands on a screen that immediately throws the player forward again, which is a dead end
	/// with no way out. So the skip is a two-shot token -- forward once, backward once -- and
	/// arriving at GAME MODE clears the active playstyle, because that screen IS the question
	/// being asked again.
	/// </summary>
	public static class PlaystyleRegistry
	{
		/// <summary>
		/// The first cluster-category value a mod should use. Klei's enum ends at
		/// <c>Special = 3</c>; starting well clear of it leaves room for the game to grow its own
		/// list without colliding, and leaves the gap legible to anyone reading a cluster YAML.
		/// Mods pick their own number at or above this and are expected not to collide with each
		/// other; <see cref="Register"/> says so in the log when two playstyles claim one.
		/// </summary>
		public const int FirstModdedClusterCategory = 100;

		/// <summary>
		/// How much wider the modal gets per added card.
		///
		/// <b>MEASURED FROM KLEI, NOT DERIVED.</b> The card's own RectTransform cannot be asked:
		/// the row is a <c>HorizontalLayoutGroup</c> and Unity has not laid it out yet when
		/// <c>OnSpawn</c> returns, so every card still reports a rect of 0x0 and anything computed
		/// from one is zero. The first live run widened the panel by 30 px for exactly that
		/// reason. What IS known is the sibling screen: <c>ClusterCategorySelectionScreen</c>
		/// carries the same 480-wide panel and sets it to 622 when it shows a third button of the
		/// same proportions. So 142 is vanilla's own answer to this exact question, and using it
		/// makes a three-card GAME MODE screen the size a three-button ASTEROID STYLE screen is.
		/// </summary>
		private const float PanelWidthPerCard = 142f;

		/// <summary>
		/// An ancestor narrower than this is a row or a cell, not the modal panel, and widening
		/// it would move the cards rather than make room for them.
		/// </summary>
		private const float MinPanelWidth = 200f;

		/// <summary>Which way the ASTEROID STYLE screen should throw the player, if at all.</summary>
		private enum Skip
		{
			None,
			Forward,
			Backward
		}

		/// <summary>
		/// Writes the new-game flow screens' subtrees to the log -- the GAME MODE screen before and
		/// after the cards are added, and the destination screen when it spawns -- every node's
		/// components and RectTransform geometry. These screens are prefabs, so nothing about how
		/// they lay themselves out or where their art lives can be read offline; this is the only
		/// way to know rather than guess, and it is left in because the next person to touch any
		/// of it will need the same ground truth.
		/// </summary>
		public static bool DumpLayout = false;

		/// <summary>
		/// How deep <see cref="DumpLayout"/> descends. The destination screen is thousands of
		/// nodes if followed to the leaves, and everything worth knowing about where a panel sits
		/// is in its first few levels.
		/// </summary>
		public static int DumpDepth = 6;

		private static readonly List<Playstyle> registered = new List<Playstyle>();
		private static Playstyle active;
		private static Skip skip = Skip.None;
		private static bool installed;

		private static MethodInfo navigateForward;
		private static MethodInfo navigateBackward;

		/// <summary>
		/// The playstyle the player is currently inside, or null for a vanilla game mode. Set
		/// when the card is clicked and cleared whenever the GAME MODE screen appears again.
		/// </summary>
		public static Playstyle Active
		{
			get { return active; }
		}

		/// <summary>Every registered playstyle, in the order the cards will appear.</summary>
		public static IEnumerable<Playstyle> Registered
		{
			get { return registered.ToArray(); }
		}

		/// <summary>
		/// Adds a playstyle. Returns false and logs if the record is unusable or its id is
		/// already taken; a refused registration costs the caller a card, nothing else.
		///
		/// Call this at mod load. The cards are built when the GAME MODE screen spawns, which is
		/// after every mod has loaded, so registration order across mods is the card order and
		/// nothing has to be timed.
		/// </summary>
		public static bool Register(Playstyle playstyle)
		{
			if (playstyle == null)
			{
				FrameworkLog.Error("PlaystyleRegistry.Register was handed null.");
				return false;
			}
			if (string.IsNullOrEmpty(playstyle.Id))
			{
				FrameworkLog.Error("PlaystyleRegistry.Register: a playstyle needs an Id.");
				return false;
			}
			if (string.IsNullOrEmpty(playstyle.Title))
			{
				FrameworkLog.Error("PlaystyleRegistry.Register: playstyle '" + playstyle.Id
					+ "' has no Title, and the card is a title.");
				return false;
			}
			for (int i = 0; i < registered.Count; i++)
			{
				if (registered[i].Id == playstyle.Id)
				{
					FrameworkLog.Error("PlaystyleRegistry.Register: '" + playstyle.Id
						+ "' is already registered; ignoring the second one.");
					return false;
				}
				if (registered[i].ClusterCategory == playstyle.ClusterCategory)
				{
					FrameworkLog.Warn("PlaystyleRegistry.Register: '" + playstyle.Id + "' and '"
						+ registered[i].Id + "' both claim cluster category "
						+ playstyle.ClusterCategory
						+ ", so the destination screen will show both their clusters under either card.");
				}
			}
			if (playstyle.ClusterCategory < FirstModdedClusterCategory)
			{
				FrameworkLog.Warn("PlaystyleRegistry.Register: '" + playstyle.Id
					+ "' claims cluster category " + playstyle.ClusterCategory
					+ ", which is inside the range the game names for itself (0-3). It will work,"
					+ " but it will share a destination list with vanilla clusters.");
			}
			registered.Add(playstyle);
			FrameworkLog.Info("playstyle '" + playstyle.Id + "' registered as \"" + playstyle.Title
				+ "\", cluster category " + playstyle.ClusterCategory + ".");
			return true;
		}

		/// <summary>
		/// Patches the two new-game-flow screens. Idempotent, so every mod that registers a
		/// playstyle may call it.
		/// </summary>
		public static void Install(Harmony harmony)
		{
			if (installed)
			{
				return;
			}
			installed = true;

			navigateForward = AccessTools.Method(typeof(NewGameFlowScreen), "NavigateForward");
			navigateBackward = AccessTools.Method(typeof(NewGameFlowScreen), "NavigateBackward");

			harmony.Patch(AccessTools.Method(typeof(ModeSelectScreen), "OnSpawn"), null,
				new HarmonyMethod(AccessTools.Method(typeof(PlaystyleRegistry), "ModeSelectPostfix")));
			harmony.Patch(AccessTools.Method(typeof(ClusterCategorySelectionScreen), "OnSpawn"), null,
				new HarmonyMethod(AccessTools.Method(typeof(PlaystyleRegistry), "CategoryScreenPostfix")));
			harmony.Patch(AccessTools.Method(typeof(ColonyDestinationSelectScreen), "OnSpawn"), null,
				new HarmonyMethod(AccessTools.Method(typeof(PlaystyleRegistry), "DestinationScreenPostfix")));
			harmony.Patch(AccessTools.Method(typeof(SettingConfig), "ShowInUI"), null,
				new HarmonyMethod(AccessTools.Method(typeof(PlaystyleRegistry), "ShowInUIPostfix")));
			harmony.Patch(AccessTools.Method(typeof(BaseNaming), "GenerateBaseNameString"),
				new HarmonyMethod(AccessTools.Method(typeof(PlaystyleRegistry), "BaseNamePrefix")));

			WorldSelectScreenBuilder.Install(harmony);
		}

		// ------------------------------------------------------------------ the GAME MODE screen

		/// <summary>
		/// Runs after Klei has wired SURVIVAL and NO SWEAT, and clones a card per registered
		/// playstyle. Arriving here at all means the mode question is open again, so it also
		/// clears whatever was chosen last time.
		/// </summary>
		private static void ModeSelectPostfix(ModeSelectScreen __instance)
		{
			active = null;
			skip = Skip.None;
			if (registered.Count == 0 || __instance == null)
			{
				return;
			}

			if (DumpLayout)
			{
				Dump(__instance.transform, "GAME MODE screen, before");
			}

			Traverse traverse = Traverse.Create(__instance);
			MultiToggle template = traverse.Field("survivalButton").GetValue<MultiToggle>();
			LocText descriptionArea = traverse.Field("descriptionArea").GetValue<LocText>();
			if (template == null || template.transform.parent == null)
			{
				FrameworkLog.Error("playstyle: ModeSelectScreen has no survival button to clone;"
					+ " the GAME MODE screen is unchanged.");
				return;
			}

			int built = 0;
			List<KBatchedAnimController> dupes = new List<KBatchedAnimController>();
			for (int i = 0; i < registered.Count; i++)
			{
				if (BuildCard(__instance, template, descriptionArea, registered[i], dupes))
				{
					built++;
				}
			}
			if (built > 0)
			{
				WidenForExtraCards(template.transform as RectTransform, built);
				AdoptIntoDupeRandomizer(template.transform.parent, dupes);
			}
			FrameworkLog.Info("playstyle: " + built + " card(s) added to the GAME MODE screen.");
			if (DumpLayout)
			{
				Dump(__instance.transform, "GAME MODE screen, after");
			}
		}

		/// <summary>
		/// One log line carrying the whole subtree: indentation for depth, every component's type
		/// name, and the RectTransform numbers that decide where a card ends up.
		/// </summary>
		internal static void Dump(Transform root, string tag)
		{
			System.Text.StringBuilder sb = new System.Text.StringBuilder();
			sb.Append("playstyle DUMP -- ").Append(tag).Append(':');
			sb.Append(" (depth limit ").Append(DumpDepth).Append(')');
			DumpNode(root, 0, sb);
			FrameworkLog.Info(sb.ToString());
		}

		private static void DumpNode(Transform t, int depth, System.Text.StringBuilder sb)
		{
			sb.Append('\n').Append(new string(' ', depth * 2)).Append(t.name);
			RectTransform rt = t as RectTransform;
			if (rt != null)
			{
				sb.Append(" rect ").Append(rt.rect.width.ToString("0")).Append('x')
					.Append(rt.rect.height.ToString("0"))
					.Append(" sd ").Append(rt.sizeDelta.x.ToString("0")).Append('x')
					.Append(rt.sizeDelta.y.ToString("0"))
					.Append(" pos ").Append(rt.anchoredPosition.x.ToString("0")).Append(',')
					.Append(rt.anchoredPosition.y.ToString("0"))
					.Append(" anch ").Append(rt.anchorMin.x.ToString("0.##")).Append(',')
					.Append(rt.anchorMin.y.ToString("0.##")).Append('-')
					.Append(rt.anchorMax.x.ToString("0.##")).Append(',')
					.Append(rt.anchorMax.y.ToString("0.##"));
			}
			if (!t.gameObject.activeSelf)
			{
				sb.Append(" INACTIVE");
			}
			Component[] comps = t.GetComponents<Component>();
			sb.Append(" {");
			for (int i = 0; i < comps.Length; i++)
			{
				if (i > 0)
				{
					sb.Append(", ");
				}
				sb.Append((comps[i] == null) ? "<missing>" : comps[i].GetType().Name);
			}
			sb.Append('}');
			if (depth >= DumpDepth)
			{
				if (t.childCount > 0)
				{
					sb.Append(" +").Append(t.childCount).Append(" child(ren) not shown");
				}
				return;
			}
			for (int i = 0; i < t.childCount; i++)
			{
				DumpNode(t.GetChild(i), depth + 1, sb);
			}
		}

		/// <summary>
		/// Clones a card WITHOUT killing the art on the one it was cloned from.
		///
		/// <b>THE PITFALL.</b> A GAME MODE card draws its duplicant and the glass tube behind it with
		/// two <c>KBatchedAnimController</c>s, and each of those carries a
		/// <c>KBatchedAnimCanvasRenderer</c> whose <c>uiMat</c> is a <b>public Material field</b>.
		/// Unity's <c>Instantiate</c> copies that reference, so a fresh clone points at the
		/// original card's live material -- and the first thing the clone's renderer does when the
		/// batch manager registers it is to destroy whatever material <c>uiMat</c> holds and make
		/// itself a new one from its batch group. So it destroys the material the ORIGINAL card is
		/// still drawing with, then builds itself a good one. Live on the first run: the new card rendered perfectly and SURVIVAL went to
		/// an empty grey box, tube and duplicant both gone.
		///
		/// <b>THE FIX.</b> Blank the field on the template for the duration of the copy and put it
		/// straight back. <c>Instantiate</c> takes its snapshot during the call, so the clone
		/// inherits a null and destroys nothing; restoring afterwards cannot reach the copy that
		/// has already been made. Nothing is destroyed and nothing leaks.
		/// </summary>
		private static GameObject CloneCard(GameObject template)
		{
			KBatchedAnimCanvasRenderer[] renderers =
				template.GetComponentsInChildren<KBatchedAnimCanvasRenderer>(includeInactive: true);
			Material[] saved = new Material[renderers.Length];
			for (int i = 0; i < renderers.Length; i++)
			{
				saved[i] = renderers[i].uiMat;
				renderers[i].uiMat = null;
			}
			GameObject clone;
			try
			{
				clone = Util.KInstantiateUI(template, template.transform.parent.gameObject,
					force_active: true);
			}
			finally
			{
				for (int i = 0; i < renderers.Length; i++)
				{
					if (renderers[i] != null)
					{
						renderers[i].uiMat = saved[i];
					}
				}
			}
			return clone;
		}

		/// <summary>
		/// Hands the new card's duplicant to the screen's own <c>UIDupeRandomizer</c>, which is
		/// what gives Klei's two cards a different randomly dressed duplicant every time the
		/// screen opens. Adding an entry rather than dressing the figure ourselves means nothing
		/// is reinvented: the card then behaves
		/// identically to the two beside it, including the hats and the occasional atmo suit.
		///
		/// Safe whichever order Unity runs things in. <c>Randomize</c> does nothing until the
		/// randomizer's own <c>Start</c> has looked up the accessory slots, and that <c>Start</c>
		/// walks whatever the array holds when it runs -- so an entry added before it lands there
		/// too.
		/// </summary>
		private static void AdoptIntoDupeRandomizer(Transform row, List<KBatchedAnimController> added)
		{
			if (row == null || added.Count == 0)
			{
				return;
			}
			UIDupeRandomizer randomizer = row.GetComponent<UIDupeRandomizer>();
			if (randomizer == null || randomizer.anims == null || randomizer.anims.Length == 0)
			{
				FrameworkLog.Warn("playstyle: no UIDupeRandomizer on the card row, so the new"
					+ " card(s) keep whichever duplicant the prefab was saved with.");
				return;
			}
			UIDupeRandomizer.AnimChoice[] grown =
				new UIDupeRandomizer.AnimChoice[randomizer.anims.Length + added.Count];
			Array.Copy(randomizer.anims, grown, randomizer.anims.Length);
			for (int i = 0; i < added.Count; i++)
			{
				UIDupeRandomizer.AnimChoice choice = randomizer.anims[0];
				choice.curBody = null;
				choice.minions = new List<KBatchedAnimController> { added[i] };
				grown[randomizer.anims.Length + i] = choice;
			}
			randomizer.anims = grown;
			randomizer.Randomize();
		}

		/// <summary>
		/// Clones one card. Everything the clone needs beyond the art -- the header colours, the
		/// title, the hover text, the click -- is re-applied here, because the fields Klei fills
		/// in <c>OnSpawn</c> are runtime delegates and Unity does not carry those through
		/// <c>Instantiate</c>.
		/// </summary>
		private static bool BuildCard(ModeSelectScreen screen, MultiToggle template,
			LocText descriptionArea, Playstyle playstyle, List<KBatchedAnimController> dupes)
		{
			GameObject clone = CloneCard(template.gameObject);
			if (clone == null)
			{
				FrameworkLog.Error("playstyle: could not clone the survival card for '"
					+ playstyle.Id + "'.");
				return false;
			}
			clone.name = "PlaystyleCard_" + playstyle.Id;
			clone.transform.SetAsLastSibling();

			MultiToggle toggle = clone.GetComponent<MultiToggle>();
			if (toggle == null)
			{
				FrameworkLog.Error("playstyle: the cloned card for '" + playstyle.Id
					+ "' has no MultiToggle; discarding it.");
				UnityEngine.Object.Destroy(clone);
				return false;
			}

			// Unity's Instantiate does not copy System.Action fields, so these are already null.
			// Cleared anyway: the cost is nothing and the alternative failure -- a card that also
			// starts a survival game -- is silent.
			toggle.onClick = null;
			toggle.onEnter = null;
			toggle.onExit = null;

			Image header = null;
			Image frame = null;
			HierarchyReferences refs = clone.GetComponent<HierarchyReferences>();
			if (refs != null)
			{
				RectTransform headerRect = refs.TryGetReference<RectTransform>("HeaderBackground");
				RectTransform frameRect = refs.TryGetReference<RectTransform>("SelectionFrame");
				if (headerRect != null)
				{
					header = headerRect.GetComponent<Image>();
				}
				if (frameRect != null)
				{
					frame = frameRect.GetComponent<Image>();
				}
			}
			if (header == null || frame == null)
			{
				FrameworkLog.Warn("playstyle: the card for '" + playstyle.Id
					+ "' is missing its HeaderBackground or SelectionFrame reference; it will"
					+ " still work, but it will not light up on hover.");
			}

			SetCardTitle(clone, header, playstyle.Title);

			Color idle = playstyle.HeaderColor;
			Color hot = Brighten(idle);
			if (header != null)
			{
				header.color = idle;
			}
			if (frame != null)
			{
				frame.SetAlpha(0f);
			}

			string blank = STRINGS.UI.FRONTEND.MODESELECTSCREEN.BLANK_DESC;
			toggle.onEnter = delegate
			{
				KMonoBehaviour.PlaySound(GlobalAssets.GetSound("HUD_Mouseover"));
				if (frame != null)
				{
					frame.SetAlpha(1f);
				}
				if (header != null)
				{
					header.color = hot;
				}
				if (descriptionArea != null)
				{
					descriptionArea.text = playstyle.Description;
				}
			};
			toggle.onExit = delegate
			{
				KMonoBehaviour.PlaySound(GlobalAssets.GetSound("HUD_Mouseover"));
				if (frame != null)
				{
					frame.SetAlpha(0f);
				}
				if (header != null)
				{
					header.color = idle;
				}
				if (descriptionArea != null)
				{
					descriptionArea.text = blank;
				}
			};
			toggle.onClick = delegate { Choose(screen, playstyle); };

			// The duplicant, so the caller can hand it to the screen's randomizer. The tube
			// behind it is a KBatchedAnimController too, which is why this picks the one with a
			// SymbolOverrideController -- only a duplicant has accessories to override.
			KBatchedAnimController[] anims =
				clone.GetComponentsInChildren<KBatchedAnimController>(includeInactive: true);
			for (int i = 0; i < anims.Length; i++)
			{
				if (anims[i].GetComponent<SymbolOverrideController>() != null)
				{
					dupes.Add(anims[i]);
					break;
				}
			}
			return true;
		}

		/// <summary>
		/// Writes the card's header text. The GAME MODE screen, unlike its sibling, keeps no
		/// reference to the label -- the titles are baked into the prefab -- so it has to be
		/// found. Under the header background first, since that is where it is; otherwise the
		/// card's first label, which on a two-label card would be the wrong one but on this card
		/// is the only one.
		/// </summary>
		private static void SetCardTitle(GameObject clone, Image header, string title)
		{
			LocText label = null;
			if (header != null)
			{
				label = header.GetComponentInChildren<LocText>(includeInactive: true);
			}
			if (label == null)
			{
				label = clone.GetComponentInChildren<LocText>(includeInactive: true);
			}
			if (label == null)
			{
				FrameworkLog.Warn("playstyle: no label found on the card for \"" + title
					+ "\", so it is still wearing the cloned card's title.");
				return;
			}
			label.SetText(title);
		}

		/// <summary>
		/// The hover colour, derived so a playstyle only has to choose one. Klei's own pair moves
		/// from <c>0.310, 0.341, 0.384</c> to <c>0.702, 0.365, 0.533</c> -- a large lift, not a
		/// subtle one -- so this is deliberately loud.
		/// </summary>
		private static Color Brighten(Color c)
		{
			return new Color(Mathf.Clamp01(c.r * 1.6f + 0.18f), Mathf.Clamp01(c.g * 1.2f + 0.06f),
				Mathf.Clamp01(c.b * 1.2f + 0.10f), c.a);
		}

		/// <summary>
		/// Widens the modal so the extra cards have somewhere to be, and logs the whole ancestor
		/// chain either way. The chain is logged because the panel is a prefab we cannot read
		/// offline: the rule below is the best guess from the sibling screen's own numbers, and
		/// the log is what lets a live run correct it instead of another guess.
		/// </summary>
		private static void WidenForExtraCards(RectTransform card, int extraCards)
		{
			if (card == null || card.parent == null)
			{
				return;
			}
			float total = PanelWidthPerCard * extraCards;

			bool widened = false;
			Transform t = card.parent;
			while (t != null)
			{
				RectTransform rt = t as RectTransform;
				if (rt != null)
				{
					bool drivenByParent = rt.parent != null
						&& rt.parent.GetComponent<LayoutGroup>() != null;
					string note = drivenByParent ? " [parent drives its width]" : "";
					if (!widened && !drivenByParent && rt.sizeDelta.x >= MinPanelWidth)
					{
						rt.sizeDelta = new Vector2(rt.sizeDelta.x + total, rt.sizeDelta.y);
						widened = true;
						note += " <- WIDENED by " + total.ToString("0.#");
					}
					FrameworkLog.Info("playstyle: ancestor '" + rt.name + "' sizeDelta "
						+ rt.sizeDelta.x.ToString("0.#") + "x" + rt.sizeDelta.y.ToString("0.#")
						+ ", rect " + rt.rect.width.ToString("0.#") + "x"
						+ rt.rect.height.ToString("0.#") + note);
				}
				t = t.parent;
			}
			if (!widened)
			{
				FrameworkLog.Warn("playstyle: found nothing to widen for " + extraCards
					+ " extra card(s); they may be clipped. The ancestor chain is logged above.");
			}
		}

		/// <summary>
		/// The card's click. Mirrors what Klei's two do -- deactivate, apply settings, go forward
		/// -- and adds the two things a playstyle is for: the destination category, and the token
		/// that carries the ASTEROID STYLE screen out of the way.
		/// </summary>
		/// <summary>
		/// Picks a registered playstyle by id, exactly as clicking its card would. Used by
		/// <see cref="NewGameAutopilot"/>; returns false if no such playstyle is registered.
		/// </summary>
		internal static bool Choose(ModeSelectScreen screen, string id)
		{
			for (int i = 0; i < registered.Count; i++)
			{
				if (registered[i].Id == id)
				{
					Choose(screen, registered[i]);
					return true;
				}
			}
			return false;
		}

		private static void Choose(ModeSelectScreen screen, Playstyle playstyle)
		{
			active = playstyle;
			skip = Skip.Forward;
			DestinationSelectPanel.ChosenClusterCategorySetting = playstyle.ClusterCategory;

			if (playstyle.ApplySettings != null)
			{
				playstyle.ApplySettings();
			}
			else if (CustomGameSettings.Instance != null)
			{
				CustomGameSettings.Instance.SetSurvivalDefaults();
			}

			FrameworkLog.Info("playstyle '" + playstyle.Id + "' chosen; destinations filtered to"
				+ " cluster category " + playstyle.ClusterCategory + ".");

			screen.Deactivate();
			navigateForward.Invoke(screen, null);
		}

		// ------------------------------------------------------------- the ASTEROID STYLE screen

		/// <summary>
		/// Carries the ASTEROID STYLE screen out of the way in whichever direction the player was
		/// travelling. Does nothing at all when no playstyle is active, which is every vanilla
		/// game.
		/// </summary>
		private static void CategoryScreenPostfix(ClusterCategorySelectionScreen __instance)
		{
			if (skip == Skip.None || __instance == null)
			{
				return;
			}
			bool forward = skip == Skip.Forward;

			// Consume the token now. Forward leaves the backward half armed, so the back button
			// from destination select passes straight through to GAME MODE; backward disarms it
			// entirely, and GAME MODE's own postfix clears the active playstyle when it arrives.
			skip = forward ? Skip.Backward : Skip.None;

			// The screen is about to leave, but it cannot leave this frame: NewGameFlow attaches
			// OnNavigateForward AFTER instantiating the screen, so the event does not exist yet
			// inside OnSpawn and calling NavigateForward here would throw. Hide it instead, and
			// travel next frame -- hidden rather than disabled, because a disabled GameObject
			// runs no coroutine and the screen would then never leave at all.
			CanvasGroup group = __instance.GetComponent<CanvasGroup>();
			if (group == null)
			{
				group = __instance.gameObject.AddComponent<CanvasGroup>();
			}
			group.alpha = 0f;
			group.blocksRaycasts = false;
			group.interactable = false;

			__instance.StartCoroutine(TravelThrough(__instance, forward));
		}

		/// <summary>
		/// Drops the rows an active playstyle hides out of every custom-game settings panel.
		/// Patched at the source rather than at each panel, because <c>ShowInUI</c> is the one
		/// question all of them ask, and a row removed after the fact would already have been
		/// built, laid out and measured.
		/// </summary>
		/// <summary>
		/// Builds the suggested colony name from the playstyle's own nouns.
		///
		/// A prefix rather than a postfix, because by the time Klei's method returns, the noun it
		/// chose is already glued into a sentence and cannot be told apart from the adjectives
		/// around it. The formats and the adjectives below are still the game's -- this replaces
		/// one word list, not the naming.
		/// </summary>
		private static bool BaseNamePrefix(ref string __result)
		{
			if (active == null || active.ColonyNouns == null || active.ColonyNouns.Count == 0)
			{
				return true;
			}
			string[] formats = LocString.GetStrings(typeof(STRINGS.NAMEGEN.COLONY.FORMATS));
			string[] adjectives = LocString.GetStrings(typeof(STRINGS.NAMEGEN.COLONY.ADJECTIVE));
			if (formats == null || formats.Length == 0 || adjectives == null
				|| adjectives.Length == 0)
			{
				return true;
			}
			string name = formats[UnityEngine.Random.Range(0, formats.Length)];
			name = PickInto(name, "{noun}", active.ColonyNouns.ToArray());
			name = PickInto(name, "{adjective}", adjectives);
			name = PickInto(name, "{adjective2}", adjectives);
			name = PickInto(name, "{adjective3}", adjectives);
			name = PickInto(name, "{adjective4}", adjectives);
			__result = name;
			return false;
		}

		private static string PickInto(string text, string token, string[] choices)
		{
			if (!text.Contains(token))
			{
				return text;
			}
			return text.Replace(token, choices[UnityEngine.Random.Range(0, choices.Length)]);
		}

		private static void ShowInUIPostfix(SettingConfig __instance, ref bool __result)
		{
			if (!__result || active == null || active.HiddenSettings == null || __instance == null)
			{
				return;
			}
			for (int i = 0; i < active.HiddenSettings.Count; i++)
			{
				if (active.HiddenSettings[i] == __instance.id)
				{
					__result = false;
					return;
				}
			}
		}

		/// <summary>
		/// Dumps the destination screen when <see cref="DumpLayout"/> asks. Nothing else, for now.
		/// </summary>
		private static void DestinationScreenPostfix(ColonyDestinationSelectScreen __instance)
		{
			if (DumpLayout && __instance != null)
			{
				Dump(__instance.transform, "destination screen");
			}
		}

		private static IEnumerator TravelThrough(ClusterCategorySelectionScreen screen, bool forward)
		{
			yield return null;
			if (screen == null)
			{
				yield break;
			}
			if (forward && active != null)
			{
				// Re-asserted rather than assumed: the screen we are skipping is the only other
				// thing that writes this, and a future change to it should not be able to leave
				// the destination list filtered to somebody else's clusters.
				DestinationSelectPanel.ChosenClusterCategorySetting = active.ClusterCategory;
			}
			screen.Deactivate();
			MethodInfo travel = forward ? navigateForward : navigateBackward;
			travel.Invoke(screen, null);
		}
	}
}
