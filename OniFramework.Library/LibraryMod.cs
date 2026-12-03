using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using KMod;

namespace OniFramework
{
	/// <summary>
	/// The library's mod entry point: applies this assembly's attribute patches, as the game's
	/// default entry point does (until the split the framework's <c>base.OnLoad</c> applied them),
	/// then checks the mod load order. Loading the library never touches the SimDLL: nothing in
	/// this assembly names it, and the swap lives in OniFramework/SimDllDelivery.cs.
	/// </summary>
	internal sealed class LibraryMod : UserMod2
	{
		public override void OnLoad(Harmony harmony)
		{
			// From here until OnAllModsLoaded, a hosted mod's patch
			// registrations are queued and then applied once, in PatchTable.HostOrder.
			PatchTable.BeginHosting();
			base.OnLoad(harmony);
			LibraryLoadOrderRepair.Check(harmony, mod);
			// Every DepthBox gets the shader look once the library bundle holds it (library 1.2).
			DepthBoxLook.Install();
			// Prefab copies under a new id resolve to their base at the four id-keyed sites.
			PrefabAliases.Install(harmony);
			// Studio buildings (livedev-buildings/<Id>.txt + .logic in any mod) register and run their flow chart
			// without OniLiveDev.
			Studio.KanimClones.Install(harmony);
			// --framework-newgame arms here too, so a vanilla playstyle (Survival) starts a new game with only the
			// library loaded; a playstyle-owning mod's own Install call is a no-op after this one. Nothing is
			// patched without the flag.
			NewGameAutopilot.Install(harmony);
		}

		/// <summary>
		/// Klei calls every mod's OnAllModsLoaded after every mod's OnLoad, and the library's first
		/// (KMod.Manager). The patch table applies the hosted
		/// mods' queued patches here in host order, skips a mod whose version floor failed, then runs
		/// the load audit (STRAY owners, dev patch-table.json). The audit runs here, not as a Manager.Load
		/// postfix: one armed inside the running Load(DLL) call first fires on Load(Strings) (from Global)
		/// and returns there, so it never runs.
		/// </summary>
		public override void OnAllModsLoaded(Harmony harmony, IReadOnlyList<Mod> mods)
		{
			base.OnAllModsLoaded(harmony, mods);
			PatchTable.ApplyHosted(mods);
		}
	}

	/// <summary>
	/// <c>LoadOrderRepair</c> (OniFramework/LoadOrderRepair.cs) for the library: the same code
	/// with this assembly's name, title and marker file, so the library moves itself above any
	/// enabled mod listed above it whose assembly references <c>OniFramework.Library</c> (the
	/// framework itself included) and restarts the game once. It has to be its own copy: a
	/// framework listed above the library fails to load, so the framework's repair never runs.
	/// Own static state and marker file, so the two repairs never share a list; if both fire in
	/// one start, the first restart wins and the other runs on the next start.
	/// </summary>
	internal static class LibraryLoadOrderRepair
	{
		private const string Title = "OniFramework.Library: mod load order";
		private const string MarkerName = "OniFramework.Library-load-order.txt";

		private static List<Mod> misplaced;
		private static Mod library;
		private static bool repaired;
		private static string reportText;

		internal static void Check(Harmony harmony, Mod self)
		{
			try
			{
				ShowReportAfterRestart(harmony);

				var manager = Global.Instance != null ? Global.Instance.modManager : null;
				if (manager == null || self == null)
					return;
				int selfIndex = manager.mods.IndexOf(self);
				if (selfIndex <= 0)
					return;

				var found = FindDependentsAbove(manager.mods, selfIndex);
				if (found.Count == 0)
					return;

				misplaced = found;
				library = self;
				// Declared in the patch table.
				PatchTable.Declare(harmony.Id, typeof(Manager), nameof(Manager.Load), null,
					PatchKind.Postfix, typeof(LibraryLoadOrderRepair), nameof(AfterLoad));
				FrameworkLog.Warn("load order: " + Titles(found, ", ") + " depend on OniFramework.Library but " +
					"are listed above it; the order is repaired and the game restarts after mods load");
			}
			catch (Exception e)
			{
				// The repair is a convenience; it must never stop the library itself loading.
				FrameworkLog.Warn("load order: check failed: " + e);
			}
		}

		private static List<Mod> FindDependentsAbove(List<Mod> mods, int selfIndex)
		{
			string ours = typeof(LibraryLoadOrderRepair).Assembly.GetName().Name;
			var dependentDirs = new List<string>();
			foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
			{
				if (asm == typeof(LibraryLoadOrderRepair).Assembly || asm.IsDynamic)
					continue;
				string location;
				AssemblyName[] refs;
				try
				{
					location = asm.Location;
					refs = asm.GetReferencedAssemblies();
				}
				catch (Exception)
				{
					continue;
				}
				if (string.IsNullOrEmpty(location))
					continue;
				foreach (var r in refs)
				{
					if (string.Equals(r.Name, ours, StringComparison.OrdinalIgnoreCase))
					{
						dependentDirs.Add(Normalize(Path.GetDirectoryName(location)));
						break;
					}
				}
			}

			var found = new List<Mod>();
			if (dependentDirs.Count == 0)
				return found;
			for (int i = 0; i < selfIndex; i++)
			{
				var m = mods[i];
				if (!m.IsEnabledForActiveDlc())
					continue;
				string root = Normalize(m.ContentPath);
				foreach (var dir in dependentDirs)
				{
					if (dir.StartsWith(root, StringComparison.OrdinalIgnoreCase))
					{
						found.Add(m);
						break;
					}
				}
			}
			return found;
		}

		private static void AfterLoad(Manager __instance)
		{
			if (repaired || misplaced == null)
				return;
			repaired = true;
			try
			{
				var mods = __instance.mods;
				int first = int.MaxValue;
				foreach (var m in misplaced)
				{
					m.SetEnabledForActiveDlc(true);
					m.Uncrash();
					first = Math.Min(first, mods.IndexOf(m));
				}
				int selfIndex = mods.IndexOf(library);
				if (first < 0 || selfIndex < 0 || first > selfIndex)
					return;
				mods.RemoveAt(selfIndex);
				mods.Insert(first, library);
				// Saves the list with the flag cleared, so the restart is a normal start.
				__instance.SetModLoadingInProgress(false);
				FrameworkLog.Warn("load order: moved OniFramework.Library above " + Titles(misplaced, ", ") +
					" and re-enabled them; restarting");

				string list = Titles(misplaced, "\n    ");
				WriteMarker(list);
				MessageBox("These mods need OniFramework.Library, but were listed above it in the mod list, " +
					"so the game could not load them:\n\n    " + list + "\n\n" +
					"OniFramework.Library has been moved above them. The game will now restart once to load " +
					"them in the right order.\n\nThis is not a crash, and it will not happen again " +
					"unless the mod order changes.");
				Restart();
			}
			catch (Exception e)
			{
				FrameworkLog.Warn("load order: repair failed: " + e);
			}
		}

		// ------------------------------------------------------------- after the restart

		private static string MarkerPath()
		{
			return Path.Combine(Manager.GetDirectory(), MarkerName);
		}

		private static void WriteMarker(string list)
		{
			try
			{
				File.WriteAllText(MarkerPath(), list);
			}
			catch (Exception e)
			{
				FrameworkLog.Warn("load order: could not write " + MarkerPath() + ": " + e.Message);
			}
		}

		/// <summary>If the previous start repaired the order, shows what it did once the main
		/// menu reports mod events. The marker is removed first, so the dialog shows once.</summary>
		private static void ShowReportAfterRestart(Harmony harmony)
		{
			string path = MarkerPath();
			if (!File.Exists(path))
				return;
			string list = File.ReadAllText(path).Trim();
			File.Delete(path);
			if (list.Length == 0)
				return;
			reportText = "OniFramework.Library found mods that depend on it listed above it in the mod list, " +
				"so they could not load. It moved itself above them and restarted the game once:\n\n    " +
				list + "\n\nThey are loaded now. Keep OniFramework.Library above any mod that uses it.";
			PatchTable.Declare(harmony.Id, typeof(Manager), nameof(Manager.Report), null,
				PatchKind.Postfix, typeof(LibraryLoadOrderRepair), nameof(AfterReport));
		}

		private static void AfterReport(UnityEngine.GameObject parent)
		{
			if (reportText == null)
				return;
			string text = reportText;
			reportText = null;
			try
			{
				Manager.Dialog(parent, Title, text);
			}
			catch (Exception e)
			{
				FrameworkLog.Warn("load order: could not show the repair dialog: " + e.Message);
			}
		}

		// ------------------------------------------------------------- helpers

		[DllImport("user32.dll", CharSet = CharSet.Unicode)]
		private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);

		[DllImport("user32.dll")]
		private static extern IntPtr GetActiveWindow();

		/// <summary>A native message box, because the repair runs before the game has any UI.
		/// It blocks until the player dismisses it.</summary>
		private static void MessageBox(string text)
		{
			const uint MB_OK = 0x0, MB_ICONINFORMATION = 0x40, MB_SETFOREGROUND = 0x10000, MB_TOPMOST = 0x40000;
			try
			{
				MessageBoxW(GetActiveWindow(), text, Title, MB_OK | MB_ICONINFORMATION | MB_SETFOREGROUND | MB_TOPMOST);
			}
			catch (Exception e)
			{
				// Not on Windows, or user32 is unavailable: the log line and the dialog after the
				// restart still say what happened.
				FrameworkLog.Warn("load order: could not show the message box: " + e.Message);
			}
		}

		/// <summary>Starts the game's Restarter, which relaunches the executable once this process
		/// exits, then ends this process at once. The game's own <c>App.Restart</c> quits at the
		/// end of the frame, and until then startup carries on over the dependents' half-loaded
		/// assemblies and raises the crash screen. The mod list is already saved.</summary>
		private static void Restart()
		{
			var self = Process.GetCurrentProcess();
			string exe = Path.GetFullPath(self.MainModule.FileName);
			Process.Start(new ProcessStartInfo(Path.Combine(Path.GetDirectoryName(exe), "Restarter.exe"))
			{
				UseShellExecute = true,
				CreateNoWindow = true,
				Arguments = "\"" + exe + "\""
			});
			self.Kill();
		}

		private static string Normalize(string path)
		{
			string full = Path.GetFullPath(path).Replace('/', Path.DirectorySeparatorChar);
			return full.EndsWith(Path.DirectorySeparatorChar.ToString()) ? full : full + Path.DirectorySeparatorChar;
		}

		private static string Titles(List<Mod> mods, string separator)
		{
			var names = new List<string>();
			foreach (var m in mods)
				names.Add(m.title);
			return string.Join(separator, names.ToArray());
		}
	}
}
