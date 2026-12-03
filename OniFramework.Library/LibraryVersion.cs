using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// <c>FrameworkVersion</c> for <c>OniFramework.Library</c>: which library a mod is
	/// talking to, whether more than one copy is loaded, and whether it is new enough. Same rules,
	/// same messages, its own VERSION file. A mod that uses only library surfaces calls
	/// <see cref="Require"/> here; a mod that also uses the simulation half calls
	/// <c>FrameworkVersion.Require</c>, and the framework itself requires its library floor.
	///
	/// MINOR advances when the public surface GAINS something; MAJOR when an existing surface
	/// CHANGES SHAPE. A floor <c>M.m</c> is met by the same <c>M</c> at a minor no lower than
	/// <c>m</c>. <see cref="Require"/> logs and returns false on a skew; it never throws.
	/// </summary>
	public static class LibraryVersion
	{
		/// <summary>
		/// Assembly simple name this guards. One place, because it appears in a scan predicate and
		/// in several messages, and a typo in the predicate would silently disable the detector.
		/// </summary>
		private const string AssemblyName = "OniFramework.Library";

		private static bool parsed;
		private static int major = -1;
		private static int minor = -1;
		private static bool duplicateReported;

		/// <summary>
		/// The full version of the loaded library: <c>MAJOR.MINOR.REV+SHA</c>, with a trailing
		/// <c>*</c> when it was built from a dirty working tree. Never null -- the csproj refuses
		/// to compile without a generated stamp, so an unstamped assembly cannot ship.
		/// </summary>
		public static string Version
		{
			get { return LibraryGeneratedVersion.Value; }
		}

		/// <summary>
		/// MAJOR component, or -1 if the stamp could not be parsed.
		/// </summary>
		public static int Major
		{
			get { Parse(); return major; }
		}

		/// <summary>
		/// MINOR component, or -1 if the stamp could not be parsed.
		/// </summary>
		public static int Minor
		{
			get { Parse(); return minor; }
		}

		/// <summary>
		/// True when this library was built from a working tree with uncommitted edits. Worth
		/// surfacing in a bug report: a dirty build's version identifies no reproducible source.
		/// </summary>
		public static bool IsDirty
		{
			get { return Version != null && Version.EndsWith("*"); }
		}

		/// <summary>
		/// The path this assembly was loaded from, or <c>null</c> for a dynamic assembly. When a
		/// duplicate is in play, the path is what distinguishes the copy that won from the copy
		/// that was meant to.
		/// </summary>
		public static string Location
		{
			get
			{
				try
				{
					return typeof(LibraryVersion).Assembly.Location;
				}
				catch (Exception)
				{
					// Thrown for a dynamic assembly. Not an error, just an absent answer.
					return null;
				}
			}
		}

		/// <summary>
		/// Declare the minimum library API a consumer needs. Call once from
		/// <c>UserMod2.OnLoad</c>, before composing anything.
		///
		/// Returns true when the loaded library satisfies the floor. Returns false -- having
		/// logged an error naming both versions and the consumer -- when it does not, leaving the
		/// decision to degrade or stop with the caller, which is the only party that knows which
		/// is right.
		///
		/// Also runs <see cref="CheckSingleInstance"/>, so a consumer that declares a floor gets
		/// the duplicate diagnosis for free and without a second call to remember.
		/// </summary>
		/// <param name="requiredMajor">MAJOR the consumer was built against.</param>
		/// <param name="requiredMinor">Lowest MINOR carrying the API the consumer calls.</param>
		/// <param name="consumer">
		/// Name of the calling mod, used in the log line. A skew message that does not say WHO
		/// wanted what is a message the reader cannot act on.
		/// </param>
		public static bool Require(int requiredMajor, int requiredMinor, string consumer)
		{
			CheckSingleInstance();

			string who = string.IsNullOrEmpty(consumer) ? "a consumer mod" : consumer;
			Parse();

			if (major < 0 || minor < 0)
			{
				// Unparseable stamp. Report it and let the consumer through: refusing to run on
				// the strength of a version string we failed to READ would turn our own bug into
				// their outage, and every other signal here says the assembly is fine.
				Debug.LogWarning("[OniFramework] LibraryVersion: could not parse version '" + Version
					+ "'; cannot verify the " + requiredMajor + "." + requiredMinor
					+ " floor required by " + who + ". Allowing.");
				return true;
			}

			if (major != requiredMajor)
			{
				FrameworkLog.Error("VERSION SKEW: " + who + " requires OniFramework.Library API "
					+ requiredMajor + "." + requiredMinor + ", but the loaded library is "
					+ Version + " (MAJOR " + major + "). A differing MAJOR means an API this mod "
					+ "calls has changed shape, so this is incompatible in both directions. "
					+ "Loaded from: " + (Location ?? "<unknown>"));
				// The host applies none of a floor-failed mod's queued patches.
				PatchTable.FloorFailed(consumer);
				return false;
			}

			if (minor < requiredMinor)
			{
				FrameworkLog.Error("VERSION SKEW: " + who + " requires OniFramework.Library API "
					+ requiredMajor + "." + requiredMinor + " or newer, but the loaded library is "
					+ Version + ". The API surface this mod calls was added after this build. "
					+ "Update OniFramework.Library. Loaded from: " + (Location ?? "<unknown>"));
				// The host applies none of a floor-failed mod's queued patches.
				PatchTable.FloorFailed(consumer);
				return false;
			}

			return true;
		}

		/// <summary>
		/// Log loudly if more than one <c>OniFramework.Library</c> is loaded in this process, naming every
		/// copy's path and which one won.
		///
		/// <b>Timing, and the limit it imposes.</b> Assemblies load lazily, so a bundled duplicate
		/// inside another mod may not be loaded yet when this runs and cannot be seen. That makes
		/// this best-effort by construction. It is therefore safe and useful to call more than once
		/// -- from <c>OnLoad</c> and again once the game is running -- so the check is cheap,
		/// repeatable, and logs at most one report per session rather than latching a clean answer
		/// it may be too early to give.
		/// </summary>
		public static void CheckSingleInstance()
		{
			if (duplicateReported)
			{
				return;
			}

			var copies = new List<Assembly>();
			try
			{
				foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
				{
					try
					{
						if (asm.GetName().Name == AssemblyName)
						{
							copies.Add(asm);
						}
					}
					catch (Exception)
					{
						// A single unreadable assembly name must not abort the scan; the copy we
						// are looking for may be the next one.
					}
				}
			}
			catch (Exception e)
			{
				Debug.LogWarning("[OniFramework] LibraryVersion: could not enumerate assemblies: " + e.Message);
				return;
			}

			if (copies.Count <= 1)
			{
				// Not latched: see the timing note above. A duplicate that has not loaded yet is
				// still able to load later.
				return;
			}

			duplicateReported = true;

			Assembly winner = typeof(LibraryVersion).Assembly;
			var report = new System.Text.StringBuilder();
			report.Append("DUPLICATE LIBRARY: ").Append(copies.Count)
				.Append(" copies of ").Append(AssemblyName).AppendLine(" are loaded in this process.");
			report.AppendLine("Mono binds one assembly per name, so ONE of these serves every mod, and any "
				+ "mod built against a different copy can fail with a TypeLoadException naming a type that "
				+ "plainly exists. The mod that throws is the VICTIM, not the cause.");

			for (int i = 0; i < copies.Count; i++)
			{
				string path;
				try { path = copies[i].Location; }
				catch (Exception) { path = "<dynamic>"; }
				report.Append(ReferenceEquals(copies[i], winner) ? "  [IN USE] " : "  [shadowed] ")
					.Append(string.IsNullOrEmpty(path) ? "<unknown path>" : path)
					.Append("  ").AppendLine(copies[i].FullName);
			}

			report.Append("FIX: OniFramework.Library must be INSTALLED AS ITS OWN MOD and referenced with "
				+ "Copy Local = false (<Private>false</Private>). Never bundle or ILMerge it into a "
				+ "consuming mod.");

			FrameworkLog.Error(report.ToString());
		}

		/// <summary>
		/// Split MAJOR and MINOR out of <c>MAJOR.MINOR.REV+SHA</c>. Tolerant on purpose: anything
		/// it cannot read leaves both at -1, which <see cref="Require"/> treats as "unknown, allow"
		/// rather than as a failed comparison.
		/// </summary>
		private static void Parse()
		{
			if (parsed)
			{
				return;
			}
			parsed = true;

			string v = Version;
			if (string.IsNullOrEmpty(v))
			{
				return;
			}

			// Cut the +SHA (and any trailing dirty marker with it) before splitting on '.', so the
			// numeric parse never sees hex.
			int plus = v.IndexOf('+');
			if (plus >= 0)
			{
				v = v.Substring(0, plus);
			}

			string[] parts = v.Split('.');
			if (parts.Length < 2)
			{
				return;
			}

			int m, n;
			if (int.TryParse(parts[0], out m) && int.TryParse(parts[1], out n))
			{
				major = m;
				minor = n;
			}
		}
	}
}
