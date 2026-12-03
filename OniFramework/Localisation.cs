using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;

namespace OniFramework
{
	/// <summary>
	/// Translating a mod's strings through the game's own pipeline.
	///
	/// WHY THIS EXISTS. ONI already translates mods: a mod declares its strings as static
	/// <c>LocString</c> fields, registers them with <c>Localization</c>, and a <c>.po</c> file
	/// for the player's language overloads them. Every mod that does this repeats the same calls
	/// in the same order with the same two pitfalls (UtilLibs' <c>LocalisationUtil</c>, PLib's
	/// <c>PLocalization</c>), so the framework does it once.
	///
	/// THE TWO PITFALLS. (1) Timing: <c>Global.Awake</c> loads mod DLLs (so runs every
	/// <c>OnLoad</c>) BEFORE <c>Localization.Initialize</c> decides the language
	/// (in Klei's <c>Global</c>), so a mod cannot pick its <c>.po</c> from
	/// <c>OnLoad</c>; the translation is applied by a postfix on <c>Initialize</c>.
	/// (2) <c>Localization.OverloadStrings</c> replaces the <c>LocString</c> fields but never
	/// calls <c>Strings.Add</c>, so anything that reads a string by key (<c>Strings.Get</c>,
	/// codex pages, <c>&lt;link&gt;</c> text) still shows English until the keys are created
	/// again from the translated fields, which <see cref="Register"/> does.
	///
	/// KEYS are vanilla's: <c>&lt;Namespace&gt;.&lt;Class&gt;.&lt;NESTED&gt;.&lt;FIELD&gt;</c>, and
	/// vanilla registers EVERY top-level class in the root's namespace in that assembly, not only
	/// the root. Put a mod's strings in a namespace of their own.
	///
	/// FILES: <c>&lt;modPath&gt;/translations/&lt;code&gt;.po</c>, where code is the game's locale
	/// code (<c>Localization.GetLocale().Code</c>, e.g. "zh", "ko", "ru"). msgctxt is the key.
	/// </summary>
	public static class Localisation
	{
		private sealed class Registration
		{
			internal Type Root;
			internal string ModPath;
		}

		private static readonly List<Registration> registrations = new List<Registration>();
		private static bool installed;

		/// <summary>
		/// Registers <paramref name="stringsRoot"/>, a static class of <c>LocString</c> fields
		/// (nested classes allowed), for translation, and gives every string its key with its
		/// English text at once. When the player's language has a
		/// <c>&lt;modPath&gt;/translations/&lt;code&gt;.po</c>, its strings replace the English
		/// once the game has chosen the language. Call from <c>OnLoad</c>;
		/// <paramref name="modPath"/> is the mod's folder (<c>UserMod2.path</c>).
		///
		/// A later call also works: the translation is then applied at once.
		/// </summary>
		public static void Register(Type stringsRoot, string modPath)
		{
			if (stringsRoot == null || string.IsNullOrEmpty(stringsRoot.Namespace))
			{
				FrameworkLog.Error("Localisation: a strings root needs a type in a namespace (got "
					+ (stringsRoot == null ? "null" : stringsRoot.FullName) + ")");
				return;
			}
			foreach (Registration existing in registrations)
			{
				if (existing.Root == stringsRoot)
				{
					return;
				}
			}

			Localization.RegisterForTranslation(stringsRoot);
			Registration registration = new Registration { Root = stringsRoot, ModPath = modPath };
			registrations.Add(registration);
			Install();

			// A locale is set only once Initialize has chosen a language other than English, so a
			// registration that arrives after that is applied now; before it, or in English, the
			// postfix (or nothing) does.
			if (Localization.GetLocale() != null)
			{
				Apply(registration);
			}
		}

		/// <summary>
		/// DEV ONLY. Writes <c>&lt;modPath&gt;/translations/&lt;namespace&gt;_template.pot</c>
		/// for translators, from <paramref name="stringsRoot"/>'s namespace, through vanilla's
		/// <c>Localization.GenerateStringsTemplate</c>. Never call this on a player's install
		/// (UtilLibs writes it every launch); call it from a dev build or a rig.
		/// </summary>
		public static void WriteTemplate(Type stringsRoot, string modPath)
		{
			if (stringsRoot == null || string.IsNullOrEmpty(stringsRoot.Namespace) || string.IsNullOrEmpty(modPath))
			{
				FrameworkLog.Error("Localisation: WriteTemplate needs a namespaced strings root and a mod path");
				return;
			}
			Localization.GenerateStringsTemplate(stringsRoot, Path.Combine(modPath, "translations"));
		}

		private static void Install()
		{
			if (installed)
			{
				return;
			}
			installed = true;
			// Declared in the patch table.
			// Declared at the first registration, so lazy.
			if (!PatchTable.Declare(PatchTable.OwnerOf(typeof(Localisation).Assembly), typeof(Localization),
				nameof(Localization.Initialize), null, PatchKind.Postfix, typeof(Localisation), nameof(InitializePostfix),
				PatchFlags.Lazy))
			{
				FrameworkLog.Error("Localisation: Localization.Initialize could not be patched; mod translations will not load");
			}
		}

		// Not attributed: a game where no mod registers strings patches nothing.
		private static void InitializePostfix()
		{
			foreach (Registration registration in registrations)
			{
				Apply(registration);
			}
		}

		private static void Apply(Registration registration)
		{
			Localization.Locale locale = Localization.GetLocale();
			if (locale == null || string.IsNullOrEmpty(locale.Code) || string.IsNullOrEmpty(registration.ModPath))
			{
				return;
			}
			string path = Path.Combine(Path.Combine(registration.ModPath, "translations"), locale.Code + ".po");
			if (!File.Exists(path))
			{
				return;
			}
			try
			{
				Dictionary<string, string> translated = Localization.LoadStringsFile(path, false);
				string ns = registration.Root.Namespace;
				string parameterErrors = string.Empty, linkErrors = string.Empty, linkCountErrors = string.Empty;
				Assembly assembly = registration.Root.Assembly;
				foreach (Type root in assembly.GetTypes())
				{
					// The same set vanilla's RegisterForTranslation keyed (its CollectLocStringTreeRoots).
					if (!root.IsClass || root.IsNested || root.Namespace != ns)
					{
						continue;
					}
					Localization.OverloadStrings(translated, ns + "." + root.Name, root,
						ref parameterErrors, ref linkErrors, ref linkCountErrors);
					LocString.CreateLocStringKeys(root, ns + ".");
				}
				FrameworkLog.Info("Localisation: " + ns + " translated from " + path + " (" + translated.Count + " strings)");
				if (parameterErrors.Length > 0 || linkErrors.Length > 0 || linkCountErrors.Length > 0)
				{
					FrameworkLog.Warn("Localisation: " + path + " has strings kept in English for mismatched parameters or links:\n"
						+ parameterErrors + linkErrors + linkCountErrors);
				}
			}
			catch (Exception e)
			{
				FrameworkLog.Error("Localisation: " + path + " failed to load: " + e.Message);
			}
		}
	}
}
