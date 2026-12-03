using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace OniFramework.NavigatorStrings
{
	/// <summary>
	/// The Navigator window's own strings. A namespace of their own because the game registers
	/// every top-level class in a strings root's namespace (see <see cref="Localisation"/>), and
	/// neither <c>Strings</c> nor <c>STRINGS</c> can be used as a name inside
	/// <c>OniFramework</c> without hiding the game's types of that name.
	/// </summary>
	public static class NAVIGATOR
	{
		public static LocString PAUSE_BUTTON = "Navigator";
		public static LocString PAUSE_BUTTON_TOOLTIP = "The periodic table and every substance in this game, with what the platform adds and plans";
		public static LocString TITLE = "NAVIGATOR";
		public static LocString OPEN_IN_NAVIGATOR = "Open in Navigator";
	}
}

namespace OniFramework
{
	/// <summary>
	/// The in-game Project Navigator: a window, opened from the pause menu, showing the periodic
	/// table and every substance the running game has, each with a card.
	/// The framework hosts it: periodic table, substances, card and one pause-menu button, built
	/// with its own widget builder from cloned Klei prefabs, with planned and missing tiles shown.
	///
	/// ONE PATCH. A postfix on <c>PauseScreen.ConfigureButtonInfos</c> adds one entry to the
	/// pause menu's button list, just above Quit. Klei calls that method from
	/// <c>OnPrefabInit</c>, <c>OnShow</c> and after a save, and it replaces the list each time,
	/// so the postfix runs on every rebuild and never adds a second entry. Klei then
	/// instantiates, styles and lays out the button itself. It is the site two corpus mods
	/// already use: ONI Together (<c>PauseScreenPatch.PauseScreen_AddInviteButton</c>) and
	/// Sgt_Imalas' ItemDropPrevention (<c>PauseScreen_Patches</c>, inserting after Options).
	///
	/// The window reads only: it touches no simulation state, stores nothing in a save, and
	/// reads no clock that reaches simulated state, so determinism and multiplayer lockstep are
	/// unaffected (C27 §2.6).
	/// </summary>
	public static class Navigator
	{
		private static bool installed;
		private static NavigatorScreen screen;

		/// <summary>The framework mod's folder; the Navigator's data files live under it.</summary>
		internal static string ContentPath { get; private set; }

		/// <summary>The built window, or null before the first open (the NAVIGATOR rig reads it).</summary>
		internal static NavigatorScreen Screen => screen;

		/// <summary>True while the window is showing.</summary>
		public static bool IsOpen => screen != null && screen.isActiveAndEnabled;

		/// <summary>
		/// Opens the window, building it on the first call. Safe from any screen: from the pause
		/// menu it hides the menu's panel the way Klei's Options button does and shows it again on
		/// close; from anywhere else it pauses the game while open, if it was running.
		/// Returns false when there is no UI to open it in (main menu, loading).
		/// </summary>
		public static bool Open()
		{
			try
			{
				if (screen == null)
				{
					screen = NavigatorScreen.Create(ParentCanvas());
					if (screen == null)
					{
						return false;
					}
				}
				screen.Open();
				return true;
			}
			catch (Exception e)
			{
				FrameworkLog.Error("Navigator: opening the window failed: " + e);
				return false;
			}
		}

		/// <summary>
		/// Opens the window at a route, the web Navigator's hash routes as an API (C27 §1.5):
		/// <c>"elements"</c> or <c>"substances"</c> for a view, <c>"element/Cu"</c> for a periodic
		/// tile's card (symbol, any case), <c>"substance/&lt;element id&gt;"</c> for one substance's
		/// card (e.g. <c>"substance/MoltenCopper"</c>, or a registered element's id). Returns false
		/// when the window cannot open or the route names nothing it can show; the window stays
		/// open on its last view in the second case. Systems and conversions have no tab in v1.
		/// </summary>
		public static bool Open(string route)
		{
			if (!Open())
			{
				return false;
			}
			try
			{
				return screen.ShowRoute(route);
			}
			catch (Exception e)
			{
				FrameworkLog.Error("Navigator: showing route '" + route + "' failed: " + e);
				return false;
			}
		}

		/// <summary>Closes the window if it is open. The built window is kept for the next open.</summary>
		public static void Close()
		{
			if (IsOpen)
			{
				screen.Close();
			}
		}

		/// <summary>
		/// Closes and destroys the built window so the next open builds it again. The periodic
		/// tiles are sized once, at build, from the canvas the window first opened in; the NAVIGATOR
		/// rig rebuilds after each UI-scale change so every scale is measured as a fresh build.
		/// </summary>
		internal static void Discard()
		{
			Close();
			if (screen != null)
			{
				UnityEngine.Object.Destroy(screen.gameObject);
			}
			screen = null;
		}

		/// <summary>
		/// The codex entry id of a substance's page, or null when the codex has none (no game
		/// loaded, or a page the game did not make). Vanilla keys an element page by
		/// <c>element.id.ToString()</c> (<c>CodexEntryGenerator_Elements</c>), which for a
		/// registered element is its hash unless something names it; so the element id and the
		/// link id in its display name are tried too.
		/// </summary>
		public static string CodexEntryOf(CatalogSubstance substance)
		{
			if (substance == null || CodexCache.entries == null)
			{
				return null;
			}
			foreach (string candidate in new[] { substance.Element.id.ToString(), substance.IdName, LinkIdIn(substance.Element.name) })
			{
				if (string.IsNullOrEmpty(candidate))
				{
					continue;
				}
				string id = CodexCache.FormatLinkID(candidate);
				if (CodexCache.entries.TryGetValue(id, out CodexEntry entry) && entry != null && !entry.disabled)
				{
					return id;
				}
			}
			return null;
		}

		/// <summary>
		/// Closes the window and the pause menu under it and opens the codex at
		/// <paramref name="entryId"/>, as a codex link does (<c>ManagementMenu.OpenCodexToEntry</c>).
		/// Returns false when there is no codex to open (no game loaded) or no such entry.
		/// </summary>
		public static bool OpenCodex(string entryId)
		{
			if (string.IsNullOrEmpty(entryId) || ManagementMenu.Instance == null || ManagementMenu.Instance.codexScreen == null
				|| CodexCache.entries == null || !CodexCache.entries.ContainsKey(CodexCache.FormatLinkID(entryId)))
			{
				return false;
			}
			try
			{
				Close();
				if (PauseScreen.Instance != null && PauseScreen.Instance.isActiveAndEnabled)
				{
					PauseScreen.Instance.Show(false);
				}
				ManagementMenu.Instance.OpenCodexToEntry(CodexCache.FormatLinkID(entryId));
				return true;
			}
			catch (Exception e)
			{
				FrameworkLog.Error("Navigator: opening the codex at '" + entryId + "' failed: " + e);
				return false;
			}
		}

		// "COPPER" from "<link=\"COPPER\">Copper</link>"; null when the name carries no link.
		private static string LinkIdIn(string name)
		{
			if (string.IsNullOrEmpty(name))
			{
				return null;
			}
			int start = name.IndexOf("<link=\"", StringComparison.Ordinal);
			if (start < 0)
			{
				return null;
			}
			start += 7;
			int end = name.IndexOf('"', start);
			return end > start ? name.Substring(start, end - start) : null;
		}

		internal static void Install(Harmony harmony, string contentPath)
		{
			if (installed)
			{
				return;
			}
			installed = true;
			ContentPath = contentPath;
			Localisation.Register(typeof(NavigatorStrings.NAVIGATOR), contentPath);
			// Declared in the patch table.
			if (!PatchTable.Declare(harmony.Id, typeof(PauseScreen), "ConfigureButtonInfos", null,
				PatchKind.Postfix, typeof(Navigator), nameof(ConfigureButtonInfosPostfix)))
			{
				FrameworkLog.Error("Navigator: PauseScreen.ConfigureButtonInfos not found; the pause menu has no Navigator button");
				return;
			}
			// Codex -> Navigator: every element page gets an "Open in Navigator" line, and a
			// click on a "navigator:" link opens that card. Both through Codex; no patch here.
			Codex.RegisterLinkScheme(LinkScheme, OnCodexLink);
			Codex.AddToElementPages(ElementPageLink);
		}

		private const string LinkScheme = "navigator:";

		private static CodexSection[] ElementPageLink(Element element)
		{
			CatalogSubstance substance = element != null ? Catalog.Get(element.id) : null;
			return substance == null ? null
				: new[] { CodexSection.Link(NavigatorStrings.NAVIGATOR.OPEN_IN_NAVIGATOR, LinkScheme + "substance/" + substance.IdName) };
		}

		// The id arrives as the codex formats it (upper case, no underscores); routes match ids in
		// any case. Always handled, so a route that names nothing never opens PAGENOTFOUND.
		private static bool OnCodexLink(string id)
		{
			string route = id.Substring(CodexCache.FormatLinkID(LinkScheme).Length);
			if (Open(route))
			{
				if (ManagementMenu.Instance != null)
				{
					ManagementMenu.Instance.CloseAll();
				}
			}
			else
			{
				Close();
				FrameworkLog.Error("Navigator: the codex link '" + id + "' names no route the window can show");
			}
			return true;
		}

		private static void ConfigureButtonInfosPostfix(ref IList<KButtonMenu.ButtonInfo> ___buttons)
		{
			try
			{
				if (___buttons == null)
				{
					return;
				}
				var list = new List<KButtonMenu.ButtonInfo>(___buttons);
				var button = new KButtonMenu.ButtonInfo(NavigatorStrings.NAVIGATOR.PAUSE_BUTTON, Action.NumActions, OnPauseButton);
				button.toolTip = NavigatorStrings.NAVIGATOR.PAUSE_BUTTON_TOOLTIP;
				int quit = list.FindIndex(b => b.text == (string)global::STRINGS.UI.FRONTEND.PAUSE_SCREEN.QUIT);
				list.Insert(quit >= 0 ? quit : list.Count, button);
				___buttons = list;
			}
			catch (Exception e)
			{
				FrameworkLog.Error("Navigator: adding the pause menu button failed: " + e);
			}
		}

		// A field-free method so a rig can press the real button and reach the same code.
		private static void OnPauseButton() => Open();

		// The pause menu's own canvas when it exists (Klei opens Options there,
		// KModalButtonMenu.ActivateChildScreen), else the screen-space overlay canvas.
		private static GameObject ParentCanvas()
		{
			if (PauseScreen.Instance != null && PauseScreen.Instance.transform.parent != null)
			{
				return PauseScreen.Instance.transform.parent.gameObject;
			}
			return GameScreenManager.Instance != null
				? GameScreenManager.Instance.GetParent(GameScreenManager.UIRenderTarget.ScreenSpaceOverlay)
				: null;
		}
	}
}
