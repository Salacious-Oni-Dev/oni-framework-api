using System;
using System.Collections.Generic;
using HarmonyLib;

namespace OniFramework
{
	/// <summary>
	/// The handler list behind every framework hook.
	///
	/// <b>ONE PATCH, MANY SUBSCRIBERS.</b> A hook owns exactly one Harmony patch on its Klei method
	/// and runs its handlers from it, in subscription order. Mods subscribe from their own
	/// <c>OnLoad</c>, which runs in mod-list order, so handlers run in the order the mods' own
	/// postfixes of equal priority used to.
	///
	/// <b>THE PATCH GOES IN AT THE FIRST SUBSCRIPTION, NOT AT LOAD.</b> A hook nobody subscribes to
	/// patches nothing, so adding the hooks changes no behaviour for a mod list that does not use
	/// them. And the patch lands at the point in mod loading where the first subscriber's own patch
	/// used to, which keeps its place among the other mods' patches on the same method.
	///
	/// <b>A HANDLER THAT THROWS IS CAUGHT, LOGGED AND SKIPPED</b>.
	/// The remaining handlers still run. As separate Harmony patches, one mod's exception aborted
	/// the Klei method for every mod after it. The log line names the handler's type and method, so
	/// the mod at fault is the one named.
	/// </summary>
	internal sealed class HookList<T> where T : Delegate
	{
		private static readonly T[] None = new T[0];

		private readonly string name;
		private readonly Action<Harmony> install;
		private readonly List<T> handlers = new List<T>();
		private T[] snapshot = None;
		private bool installed;

		/// <param name="name">The hook's public name, for the log (e.g. "GameEvents.GameSpawned").</param>
		/// <param name="install">Applies the hook's one Harmony patch; called once, at the first
		/// <see cref="Add"/>.</param>
		internal HookList(string name, Action<Harmony> install)
		{
			this.name = name;
			this.install = install;
		}

		/// <summary>The handlers, in subscription order. A copy taken at the last change, so a
		/// handler may subscribe or unsubscribe while the list is being run.</summary>
		internal T[] Handlers
		{
			get { return snapshot; }
		}

		internal void Add(T handler)
		{
			if (handler == null)
			{
				return;
			}
			handlers.Add(handler);
			snapshot = handlers.ToArray();
			if (installed)
			{
				return;
			}
			installed = true;
			try
			{
				install(Hooks.Harmony);
			}
			catch (Exception e)
			{
				// A hook that cannot patch would drop its subscribers' behaviour without a word;
				// the game build has moved under it. Said loudly, once. The install
				// is a PatchTable.Declare, which logs a moved target as MISSING itself and returns
				// false; this catch is left for an install that throws anyway.
				FrameworkLog.Error(name + ": could not patch its Klei method, so no handler of it will run: " + e);
			}
		}

		internal void Remove(T handler)
		{
			if (handler != null && handlers.Remove(handler))
			{
				snapshot = handlers.ToArray();
			}
		}

		/// <summary>Logs a handler's exception. The caller then runs the next handler.</summary>
		internal void Fail(T handler, Exception e)
		{
			var m = handler.Method;
			string who = (m.DeclaringType != null ? m.DeclaringType.FullName + "." : "") + m.Name;
			FrameworkLog.Error(name + ": handler " + who + " threw; the other handlers still ran: " + e);
		}
	}

	/// <summary>The Harmony instance every library hook patches with, in both assemblies.</summary>
	internal static class Hooks
	{
		internal const string HarmonyId = "OniFramework.hooks";

		internal static readonly Harmony Harmony = new Harmony(HarmonyId);

		internal static HarmonyMethod Method(Type type, string name)
		{
			return new HarmonyMethod(AccessTools.Method(type, name));
		}

		/// <summary>The Klei method, or an exception naming it, so <see cref="HookList{T}"/> logs
		/// which member moved instead of Harmony's bare null-argument error.</summary>
		internal static System.Reflection.MethodInfo Target(Type type, string name, Type[] args = null)
		{
			var m = AccessTools.Method(type, name, args);
			if (m == null)
			{
				throw new MissingMethodException(type.FullName, name);
			}
			return m;
		}
	}
}
