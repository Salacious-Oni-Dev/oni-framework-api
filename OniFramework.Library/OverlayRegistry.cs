using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// What a new overlay needs in the three places ONI keeps overlays.
	/// </summary>
	public sealed class OverlaySpec
	{
		/// <summary>The overlay's id: what <c>OverlayScreen.ToggleOverlay</c> takes and the mode's
		/// <c>ViewMode()</c> returns.</summary>
		public HashedString Id;

		/// <summary>Makes the mode. Called once per <c>OverlayScreen</c>, i.e. once per game load.</summary>
		public Func<OverlayModes.Mode> CreateMode;

		/// <summary>The overlay-bar button's text. Null: no button.</summary>
		public string ButtonText;

		/// <summary>The button's sprite name, e.g. "overlay_logic".</summary>
		public string Icon = "overlay_logic";

		/// <summary>The button's sprite, made at runtime. Set: the button uses it in
		/// place of <see cref="Icon"/>, through Klei's <c>ToggleInfo.getSpriteCB</c>, the only way to
		/// show a sprite that is not in the game's sprite-name table.</summary>
		public Func<Sprite> IconSprite;

		/// <summary>The overlay's cell colour: what <c>SimDebugView</c> paints each
		/// cell with while the overlay is on. Null: none is registered, and the mode paints itself
		/// or the overlay has no cell colour.</summary>
		public Func<SimDebugView, int, Color> ColourFunc;

		/// <summary>The tech that unlocks the button; empty for none.</summary>
		public string RequiredTech = "";

		/// <summary>The button's hotkey. <c>Action.NumActions</c> is none.</summary>
		public global::Action HotKey = global::Action.NumActions;

		/// <summary>The button's tooltip text and header; the header defaults to <see cref="ButtonText"/>.</summary>
		public string Tooltip = "";

		public string TooltipHeader;

		/// <summary>The legend's title as a string key (the legend looks it up by name). Null: no
		/// legend entry, and the legend and its filter toggles stay hidden in this overlay.</summary>
		public string LegendNameKey;

		/// <summary>The legend's rows; empty for a legend filled by the mode itself.</summary>
		public List<OverlayLegend.OverlayInfoUnit> LegendUnits;

		/// <summary>Whether the mode fills the legend itself (<c>isProgrammaticallyPopulated</c>).</summary>
		public bool LegendProgrammatic = true;
	}

	/// <summary>
	/// Adds an overlay to the game: its mode, its button and its legend entry.
	/// ONI has no registration API for overlays. Before R2 each mod that added one patched the same
	/// three Klei methods by reflection (Mod 1 and Mod 5, one patch each), and the legend prefix of
	/// one and postfix of the other made the result depend on load order. Register from the mod's
	/// <c>OnLoad</c>; the fw patches each of the three methods once, at the first registration:
	/// <list type="bullet">
	/// <item><c>OverlayScreen.RegisterModes</c> postfix: each spec's mode, through Klei's own private
	/// <c>RegisterMode</c>.</item>
	/// <item><c>OverlayMenu.InitializeToggles</c> postfix: each spec's button, after Klei's.</item>
	/// <item><c>OverlayLegend.OnSpawn</c> prefix: each spec's legend entry, in place before the legend
	/// resolves its names and builds itself.</item>
	/// <item><c>SimDebugView.OnPrefabInit</c> postfix: each spec's
	/// <see cref="OverlaySpec.ColourFunc"/> into Klei's private <c>getColourFuncs</c>.</item>
	/// </list>
	/// The four are records in the patch table, marked lazy: nothing is patched until a
	/// mod registers an overlay.
	/// </summary>
	public static class OverlayRegistry
	{
		private static readonly List<OverlaySpec> specs = new List<OverlaySpec>();
		private static bool installed;

		/// <summary>Adds <paramref name="spec"/>. Registering the same id twice replaces it. False, with
		/// a warning, for a spec with no id or no mode factory.</summary>
		public static bool Register(OverlaySpec spec)
		{
			if (spec == null || !spec.Id.IsValid || spec.CreateMode == null)
			{
				FrameworkLog.Warn("OverlayRegistry.Register needs a spec with an id and a CreateMode. Ignored.");
				return false;
			}
			specs.RemoveAll(s => s.Id == spec.Id);
			specs.Add(spec);
			Install();
			return true;
		}

		/// <summary>Every registered spec, in registration order. A copy.</summary>
		public static OverlaySpec[] Registered
		{
			get { return specs.ToArray(); }
		}

		private static void Install()
		{
			if (installed)
			{
				return;
			}
			installed = true;
			// Declared in the patch table. A target that has moved is logged MISSING by the table and the others still apply.
			string owner = PatchTable.OwnerOf(typeof(OverlayRegistry).Assembly);
			PatchTable.Declare(owner, typeof(OverlayScreen), "RegisterModes", null, PatchKind.Postfix,
				typeof(OverlayRegistry), nameof(RegisterModesPostfix), PatchFlags.Lazy);
			PatchTable.Declare(owner, typeof(OverlayMenu), "InitializeToggles", null, PatchKind.Postfix,
				typeof(OverlayRegistry), nameof(InitializeTogglesPostfix), PatchFlags.Lazy);
			PatchTable.Declare(owner, typeof(OverlayLegend), "OnSpawn", null, PatchKind.Prefix,
				typeof(OverlayRegistry), nameof(LegendOnSpawnPrefix), PatchFlags.Lazy);
			PatchTable.Declare(owner, typeof(SimDebugView), "OnPrefabInit", null, PatchKind.Postfix,
				typeof(OverlayRegistry), nameof(SimDebugViewOnPrefabInitPostfix), PatchFlags.Lazy);
		}

		private static string Name(OverlaySpec s)
		{
			return s.Id.ToString();
		}

		private static void RegisterModesPostfix(OverlayScreen __instance)
		{
			MethodInfo register = AccessTools.Method(typeof(OverlayScreen), "RegisterMode");
			if (register == null)
			{
				FrameworkLog.Error("OverlayRegistry: OverlayScreen.RegisterMode is gone; no overlay modes added.");
				return;
			}
			foreach (OverlaySpec s in specs)
			{
				try
				{
					register.Invoke(__instance, new object[] { s.CreateMode() });
				}
				catch (Exception e)
				{
					FrameworkLog.Error("OverlayRegistry: overlay " + Name(s) + " mode was not added: " + e);
				}
			}
		}

		private static void InitializeTogglesPostfix(OverlayMenu __instance)
		{
			IList toggles = AccessTools.Field(typeof(OverlayMenu), "overlayToggleInfos")?.GetValue(__instance) as IList;
			Type info = AccessTools.Inner(typeof(OverlayMenu), "OverlayToggleInfo");
			if (toggles == null || info == null)
			{
				FrameworkLog.Error("OverlayRegistry: OverlayMenu has changed shape; no overlay buttons added.");
				return;
			}
			foreach (OverlaySpec s in specs)
			{
				if (s.ButtonText == null)
				{
					continue;
				}
				try
				{
					// (text, icon_name, sim_view, required_tech_item, hotKey, tooltip, tooltip_header)
					object toggle = Activator.CreateInstance(info, new object[]
					{
						s.ButtonText, s.IconSprite != null ? null : s.Icon, s.Id, s.RequiredTech ?? "", s.HotKey,
						s.Tooltip ?? "", s.TooltipHeader ?? s.ButtonText
					});
					if (s.IconSprite != null)
					{
						// Setup prefers getSpriteCB over the icon name (KIconToggleMenu.RefreshButtons).
						((KIconToggleMenu.ToggleInfo)toggle).getSpriteCB = s.IconSprite;
					}
					toggles.Add(toggle);
				}
				catch (Exception e)
				{
					FrameworkLog.Error("OverlayRegistry: overlay " + Name(s) + " button was not added: " + e);
				}
			}
		}

		private static void SimDebugViewOnPrefabInitPostfix(SimDebugView __instance)
		{
			Dictionary<HashedString, Func<SimDebugView, int, Color>> funcs =
				AccessTools.Field(typeof(SimDebugView), "getColourFuncs")?.GetValue(__instance)
					as Dictionary<HashedString, Func<SimDebugView, int, Color>>;
			if (funcs == null)
			{
				FrameworkLog.Error("OverlayRegistry: SimDebugView.getColourFuncs is gone; no overlay colours added.");
				return;
			}
			foreach (OverlaySpec s in specs)
			{
				if (s.ColourFunc != null)
				{
					funcs[s.Id] = s.ColourFunc;
				}
			}
		}

		private static void LegendOnSpawnPrefix(OverlayLegend __instance)
		{
			List<OverlayLegend.OverlayInfo> list =
				AccessTools.Field(typeof(OverlayLegend), "overlayInfoList")?.GetValue(__instance) as List<OverlayLegend.OverlayInfo>;
			if (list == null)
			{
				FrameworkLog.Error("OverlayRegistry: OverlayLegend.overlayInfoList is gone; no legend entries added.");
				return;
			}
			foreach (OverlaySpec s in specs)
			{
				// The list comes from the prefab, so a second legend (or a reload) already has the entry.
				if (s.LegendNameKey == null || list.Exists(i => i.mode == s.Id))
				{
					continue;
				}
				list.Add(new OverlayLegend.OverlayInfo
				{
					name = s.LegendNameKey,
					mode = s.Id,
					infoUnits = s.LegendUnits != null
						? new List<OverlayLegend.OverlayInfoUnit>(s.LegendUnits)
						: new List<OverlayLegend.OverlayInfoUnit>(),
					diagrams = new List<GameObject>(),
					isProgrammaticallyPopulated = s.LegendProgrammatic
				});
			}
		}
	}
}
