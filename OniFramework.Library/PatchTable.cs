extern alias H3;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using KMod;
using UnityEngine;
// The engine. Plain HarmonyLib below is the game's 0Harmony 2.4.2 (the public surface and the
// shared patch-state readers); every patch this table applies goes through Harmony 3.
using Harmony3 = H3::HarmonyLib.Harmony;
using HarmonyMethod3 = H3::HarmonyLib.HarmonyMethod;

namespace OniFramework
{
	/// <summary>Which Harmony patch kind a <see cref="PatchTable"/> record applies.</summary>
	public enum PatchKind
	{
		Prefix,
		Postfix,
		Transpiler,
		Finalizer
	}

	/// <summary>Flags on a <see cref="PatchTable"/> record.</summary>
	[Flags]
	public enum PatchFlags
	{
		None = 0,
		/// <summary>Declared when its hook gets its first subscriber, not at load (the R2 hooks).
		/// A lazy record nobody needed is not missing.</summary>
		Lazy = 1,
		/// <summary>The patch depends on the target's body, not only its signature. asmdiff
		/// <c>check-table</c> fails it on IL-CHANGED, as it does every transpiler.</summary>
		IlSensitive = 2,
		/// <summary>The design's "kind enforcer": the patch removes other owners' patches by
		/// design (the BuildingClaims enforcer).</summary>
		Enforcer = 4
	}

	/// <summary>One patch in the table: what it targets, what it applies, and who owns it.</summary>
	public sealed class PatchRecord
	{
		/// <summary><c>owner:PatchClass.Method</c>; unique per patch method.</summary>
		public string Id;
		/// <summary>The Harmony owner string, <c>OniFramework/&lt;Assembly&gt;</c> for a registered mod.</summary>
		public string Owner;
		/// <summary>The target type's full name.</summary>
		public string TargetType;
		/// <summary>The target member, <c>.ctor</c> or <c>.cctor</c> for constructors.</summary>
		public string Member;
		/// <summary>The target's argument types as declared, or null when the declaration named none.</summary>
		public string[] Args;
		public MethodType MethodType;
		public PatchKind Kind;
		/// <summary>The patch method, <c>Namespace.PatchClass.Method</c>.</summary>
		public string Method;
		public int Priority = -1;
		public string[] Before;
		public string[] After;
		public PatchFlags Flags;
		/// <summary><c>attribute</c> (a [HarmonyPatch] class applied by <see cref="PatchTable.Register"/>)
		/// or <c>declare</c> (a <see cref="PatchTable.Declare"/> call).</summary>
		public string Source;
		/// <summary>False when the target or the patch method did not resolve (logged MISSING).</summary>
		public bool Applied;
	}

	/// <summary>
	/// THE DECLARED PATCH TABLE AND ITS ONE APPLIER.
	///
	/// <b>EVERY PATCH IS A RECORD.</b> Attribute patches stay <c>[HarmonyPatch]</c> classes and
	/// a mod applies them with <see cref="Register"/> instead of <c>base.OnLoad</c>'s
	/// <c>PatchAll</c>. A hand-written <c>harmony.Patch(...)</c> site becomes one
	/// <see cref="Declare"/> call, written with constant arguments, so asmdiff reads it from the
	/// dll as it reads the attributes (Q1 option a). Both land in one runtime table.
	///
	/// <b>ONE APPLIER, PER-MOD OWNER STRINGS</b> (Q3 option a). This class applies every record,
	/// but each owner keeps its own Harmony id (<see cref="OwnerOf"/>), so
	/// <c>Harmony.GetPatchInfo</c> still names the mod in a conflict.
	///
	/// <b>A TARGET THAT DOES NOT RESOLVE SKIPS ITS RECORD, NOT THE MOD.</b> It is logged
	/// <c>MISSING</c> and the other records still apply. Harmony's <c>PatchAll</c> throws at the
	/// first class it cannot patch and leaves every later class of the mod unapplied.
	///
	/// <b>THE LOAD AUDIT</b> (Q2 option a). Once every mod has loaded its dll, each Harmony owner
	/// with patches outside the table is logged once as <c>STRAY</c>, with its count and first
	/// target. A third-party mod does this by design, so the line is information. On a dev
	/// install (a <c>DevData</c> directory) the table and every stray patch are written to
	/// <c>DevData/patch-table.json</c>.
	///
	/// <b>HARMONY 2 MODS</b> (coexist and warn). A mod that
	/// patches through the game's Harmony 2.4.2 keeps working beside the table's Harmony 3; each such
	/// owner is warned ONCE per game process: a log line at the audit, and again for any owner first seen
	/// by the one rescan at the first <c>Game.OnSpawn</c>, then one non-pausing notification in the game
	/// listing them (never an auto dialog). The framework's own assemblies are not warned.
	/// </summary>
	public static class PatchTable
	{
		private const string OwnerPrefix = "OniFramework/";

		private static readonly List<PatchRecord> records = new List<PatchRecord>();
		private static readonly Dictionary<string, Harmony3> harmonies = new Dictionary<string, Harmony3>();
		private static readonly HashSet<MethodInfo> declaredMethods = new HashSet<MethodInfo>();
		private static bool audited;
		private static bool rescanned;
		// Harmony 2 owners already warned in the log, in first-seen order, and those already in the notice.
		private static readonly List<string> warned2x = new List<string>();
		private static readonly HashSet<string> noticed2x = new HashSet<string>();
		// owner:method of every UNRECORDED / R5-FOLLOWUP patch already logged.
		private static readonly HashSet<string> reportedUnrecorded = new HashSet<string>();
		private const string Harmony2Text = " patches through Harmony 2; migrate to the SDK Harmony 3 patch table; " +
			"compatibility is best-effort and may have issues.";

		// Host order and startup gate: defer, then apply in host order. Klei calls each mod's OnLoad in mods.json order, then each mod's OnAllModsLoaded, the library's
		// first (Klei's KMod.Manager and KMod.Mod). Between the library's OnLoad and its OnAllModsLoaded a
		// hosted mod's Register and Declare calls are queued here, then applied once in HostOrder.
		private static readonly string[] hostOrder =
		{
			"OniFramework.Library", "OniFramework", "Mod2MatterEnvironment", "Mod1ThermoFluid",
			"Mod3DynamicPlanet", "Mod4PlanetaryLogistics", "Mod6RocketInteriors", "Mod5AutomationIc10"
		};
		/// <summary>Host slots below this index (the library and the framework) are never deferred: both load
		/// first, and the framework's SimDLL delivery and load-order repair need their patches at once.</summary>
		private const int FirstDeferredSlot = 2;
		private static bool hosting;
		private static bool hostApplied;
		private static readonly List<HostedOp> hostedOps = new List<HostedOp>();
		private static readonly HashSet<string> floorFailed = new HashSet<string>(StringComparer.Ordinal);
		// Each owner's mod assembly, from its Register(assembly, ...).
		// A Declare queues under its owner's assembly, so its host slot and version-floor skip follow the
		// mod that owns it, not wherever the patch type happens to live.
		private static readonly Dictionary<string, Assembly> ownerAssemblies = new Dictionary<string, Assembly>(StringComparer.Ordinal);
		private static readonly HashSet<string> unmappedOwners = new HashSet<string>(StringComparer.Ordinal);

		private sealed class HostedOp
		{
			internal string Assembly;
			internal string Owner;
			internal int Slot;
			internal int Sequence;
			internal PatchRecord Record;
			internal System.Action Apply;
		}

		/// <summary>
		/// The assemblies the library hosts, in the order their patches are
		/// applied (assembly names). A mod listed here and loaded after the library has its
		/// <see cref="Register(Assembly, Harmony)"/> and <see cref="Declare"/> calls from its <c>OnLoad</c>
		/// queued, then applied in this order at the library's <c>OnAllModsLoaded</c>, after every version
		/// floor is known. Every other assembly, and any call made after the load, applies at once.
		/// </summary>
		public static IList<string> HostOrder
		{
			get { return Array.AsReadOnly(hostOrder); }
		}

		/// <summary>
		/// The startup gate: marks <paramref name="consumer"/> (its assembly
		/// name, as passed to <c>Require</c>) as having failed a version floor. A hosted mod so marked gets
		/// none of its queued patches: the host logs it once as <c>HOST SKIP</c>, instead of applying patches
		/// built against an API the loaded library or framework does not have. <c>LibraryVersion.Require</c>
		/// calls it; <c>FrameworkVersion.Require</c> (fw) calls it for the framework floor.
		/// </summary>
		public static void FloorFailed(string consumer)
		{
			if (!string.IsNullOrEmpty(consumer))
			{
				floorFailed.Add(consumer);
			}
		}

		/// <summary>The records so far, in the order they were applied.</summary>
		public static IList<PatchRecord> Records
		{
			get { return records.AsReadOnly(); }
		}

		/// <summary>The Harmony owner string for a mod assembly: <c>OniFramework/&lt;AssemblyName&gt;</c>.</summary>
		public static string OwnerOf(Assembly assembly)
		{
			if (assembly == null)
			{
				throw new ArgumentNullException("assembly");
			}
			return OwnerPrefix + assembly.GetName().Name;
		}

		/// <summary>
		/// Applies every <c>[HarmonyPatch]</c> class of <paramref name="assembly"/> under its owner
		/// string, one class at a time, and records each patch. Call it from the mod's
		/// <c>OnLoad</c> in place of <c>base.OnLoad(harmony)</c>. A class that fails is logged
		/// <c>MISSING</c> and skipped; the rest still apply. Returns the number of failed classes.
		/// </summary>
		public static int Register(Assembly assembly)
		{
			string owner = OwnerOf(assembly);
			return RegisterOrQueue(owner, HarmonyFor(owner), assembly);
		}

		/// <summary>
		/// As <see cref="Register(Assembly)"/>,
		/// but under the Harmony instance Klei handed the mod's <c>OnLoad</c>, so the owner string
		/// is the mod's staticID. A mod passes its <c>OnLoad</c> harmony here and <c>harmony.Id</c>
		/// to its <see cref="Declare"/> calls, because Klei names a mod in its crash report only
		/// for methods patched under that id (Klei's <c>KMod.DLLLoader</c> builds
		/// <c>patched_methods</c> from <c>Owners.Contains(harmonyId)</c> right after
		/// <c>OnLoad</c>; <c>KMod.Manager</c> matches it against the stack).
		/// </summary>
		public static int Register(Assembly assembly, Harmony harmony)
		{
			if (harmony == null)
			{
				throw new ArgumentNullException("harmony");
			}
			// Only the id is taken from Klei's 2.4.2 instance. The patches go through the
			// Harmony 3 instance of the same id; the two engines share Harmony's patch state, so
			// Klei's patched_methods (KMod.DLLLoader, a 2.4.2 GetPatchedMethods filtered by this id)
			// still finds them and its crash report still names the mod.
			return RegisterOrQueue(harmony.Id, HarmonyFor(harmony.Id), assembly);
		}

		/// <summary>A hosted mod's Register made during the load is queued and
		/// returns 0; its failed classes are logged <c>MISSING</c> when the host applies it.</summary>
		private static int RegisterOrQueue(string owner, Harmony3 harmony, Assembly assembly)
		{
			if (assembly != null && !ownerAssemblies.ContainsKey(owner))
			{
				ownerAssemblies[owner] = assembly;
			}
			if (Queue(assembly, owner, null, () => RegisterUnder(owner, harmony, assembly)))
			{
				return 0;
			}
			return RegisterUnder(owner, harmony, assembly);
		}

		private static int RegisterUnder(string owner, Harmony3 harmony, Assembly assembly)
		{
			int failed = 0;
			foreach (var type in AccessTools.GetTypesFromAssembly(assembly))
			{
				// Harmony.PatchAll(Assembly) only processes a type with a class-level Harmony attribute
				// (DoIf(type => type.HasHarmonyAttribute(), ...), in both 2.4.2.0 and 3.0.0-rc.4).
				// The PatchClassProcessor constructor has no such skip in either version, and this loop calls
				// CreateClassProcessor directly, so without the filter it calls any Prepare/Cleanup method and
				// patches Prefix/Postfix methods with no target. Keep PatchAll's rule.
				if (!HasHarmonyAttribute(type))
				{
					continue;
				}
				try
				{
					// Harmony 3 reads the mod's 2.4.2 [HarmonyPatch] attributes by type name
					// (AttributePatch: BaseType.FullName == "HarmonyLib.HarmonyAttribute").
					harmony.CreateClassProcessor(type).Patch();
				}
				catch (Exception e)
				{
					failed++;
					FrameworkLog.Error("patch table: MISSING " + owner + ":" + type.FullName +
						" could not be applied; the mod's other patches still apply: " + Inner(e).Message);
				}
			}
			RecordAttributePatches(owner, harmony, assembly);
			return failed;
		}

		/// <summary>Whether <paramref name="type"/> carries a class-level Harmony attribute of either Harmony
		/// (matched by name, as Harmony 3 does), the condition Harmony 2 requires before processing a class.</summary>
		private static bool HasHarmonyAttribute(Type type)
		{
			object[] attributes;
			try
			{
				attributes = type.GetCustomAttributes(true);
			}
			catch (Exception)
			{
				return true; // unreadable attributes: let the processor report it as MISSING.
			}
			foreach (var a in attributes)
			{
				for (var t = a.GetType(); t != null; t = t.BaseType)
				{
					if (t.FullName == "HarmonyLib.HarmonyAttribute")
					{
						return true;
					}
				}
			}
			return false;
		}

		/// <summary>
		/// Applies one hand-written patch under <paramref name="owner"/> and records it. Pass
		/// constant arguments: asmdiff reads them from the dll. Returns false, after logging
		/// <c>MISSING</c>, when the target or the patch method does not resolve or Harmony refuses
		/// the patch; nothing throws.
		/// </summary>
		/// <param name="owner">The owner string, <see cref="OwnerOf"/> of the declaring mod.</param>
		/// <param name="type">The Klei type that declares the target.</param>
		/// <param name="member">The target method or property name; ignored for constructors.</param>
		/// <param name="args">The target's argument types, or null for the only overload.</param>
		/// <param name="kind">Prefix, postfix, transpiler or finalizer.</param>
		/// <param name="patchType">The type that declares the patch method.</param>
		/// <param name="patchMethod">The patch method's name.</param>
		public static bool Declare(string owner, Type type, string member, Type[] args, PatchKind kind,
			Type patchType, string patchMethod, PatchFlags flags = PatchFlags.None, int priority = -1,
			string[] before = null, string[] after = null, MethodType methodType = MethodType.Normal)
		{
			var record = new PatchRecord
			{
				Owner = owner,
				TargetType = type != null ? type.FullName : "?",
				Member = methodType == MethodType.Constructor ? ".ctor"
					: methodType == MethodType.StaticConstructor ? ".cctor" : member,
				Args = args != null ? Array.ConvertAll(args, a => a != null ? a.FullName : "?") : null,
				MethodType = methodType,
				Kind = kind,
				Method = (patchType != null ? patchType.FullName : "?") + "." + patchMethod,
				Priority = priority,
				Before = before,
				After = after,
				Flags = flags,
				Source = "declare"
			};
			record.Id = owner + ":" + record.Method;
			records.Add(record);

			if (string.IsNullOrEmpty(owner) || type == null || patchType == null)
			{
				FrameworkLog.Error("patch table: MISSING " + record.Id + ": owner, type and patch type are required");
				return false;
			}
			var target = Resolve(type, member, args, methodType);
			if (target == null)
			{
				FrameworkLog.Error("patch table: MISSING " + record.Id + " -> " + Describe(record) +
					": the target does not resolve in this game build; skipped");
				return false;
			}
			var method = AccessTools.Method(patchType, patchMethod);
			if (method == null)
			{
				FrameworkLog.Error("patch table: MISSING " + record.Id + ": no patch method " + record.Method);
				return false;
			}
			// HarmonyMethod(method) already carries the patch method's own [HarmonyPriority],
			// [HarmonyBefore] and [HarmonyAfter]; a declared value overrides them only when given.
			var hm = new HarmonyMethod3(method);
			if (priority != -1)
			{
				hm.priority = priority;
			}
			if (before != null)
			{
				hm.before = before;
			}
			if (after != null)
			{
				hm.after = after;
			}
			// A hosted mod's load-time record is queued; it has resolved, so it
			// returns true, and a refusal by Harmony is logged MISSING when the host applies it.
			if (Queue(QueueAssembly(owner, patchType), owner, record, () => ApplyDeclared(record, owner, target, method, hm, kind)))
			{
				return true;
			}
			return ApplyDeclared(record, owner, target, method, hm, kind);
		}

		private static bool ApplyDeclared(PatchRecord record, string owner, MethodBase target, MethodInfo method,
			HarmonyMethod3 hm, PatchKind kind)
		{
			try
			{
				var harmony = HarmonyFor(owner);
				switch (kind)
				{
					case PatchKind.Prefix:
						harmony.Patch(target, prefix: hm);
						break;
					case PatchKind.Postfix:
						harmony.Patch(target, postfix: hm);
						break;
					case PatchKind.Transpiler:
						harmony.Patch(target, transpiler: hm);
						break;
					default:
						harmony.Patch(target, finalizer: hm);
						break;
				}
			}
			catch (Exception e)
			{
				FrameworkLog.Error("patch table: MISSING " + record.Id + " -> " + Describe(record) +
					": Harmony refused it; skipped: " + Inner(e).Message);
				return false;
			}
			declaredMethods.Add(method);
			record.Applied = true;
			return true;
		}

		// ------------------------------------------------------------- host

		/// <summary>Opens the host window. Called first thing by the library's own <c>OnLoad</c>.</summary>
		internal static void BeginHosting()
		{
			if (!hostApplied)
			{
				hosting = true;
			}
		}

		/// <summary>The assembly a Declare queues under: its owner's, from <see cref="Register(Assembly, Harmony)"/>,
		/// else the patch type's, logged once per owner while the host window is open.</summary>
		private static Assembly QueueAssembly(string owner, Type patchType)
		{
			Assembly assembly;
			if (ownerAssemblies.TryGetValue(owner, out assembly))
			{
				return assembly;
			}
			assembly = patchType.Assembly;
			if (hosting && unmappedOwners.Add(owner))
			{
				FrameworkLog.Info("patch table: HOST owner " + owner + " has no Register(assembly, harmony) before its first Declare; " +
					"its declared patches queue by patch-type assembly " + assembly.GetName().Name);
			}
			return assembly;
		}

		private static int SlotOf(string assemblyName)
		{
			return Array.IndexOf(hostOrder, assemblyName);
		}

		/// <summary>Queues <paramref name="apply"/> when the window is open and <paramref name="assembly"/> is a
		/// hosted mod; returns false (apply now) otherwise.</summary>
		private static bool Queue(Assembly assembly, string owner, PatchRecord record, System.Action apply)
		{
			if (!hosting || assembly == null)
			{
				return false;
			}
			string name = assembly.GetName().Name;
			int slot = SlotOf(name);
			if (slot < FirstDeferredSlot)
			{
				return false;
			}
			hostedOps.Add(new HostedOp
			{
				Assembly = name,
				Owner = owner,
				Slot = slot,
				Sequence = hostedOps.Count,
				Record = record,
				Apply = apply
			});
			return true;
		}

		/// <summary>
		/// Closes the host window: applies every queued record once, in <see cref="HostOrder"/> and, within
		/// a mod, in call order; skips a mod whose version floor failed (<see cref="FloorFailed"/>); gives
		/// Klei back each mod's <c>patched_methods</c>, built as Klei's KMod.DLLLoader builds it right
		/// after <c>OnLoad</c> (empty then for a hosted mod), so Klei's crash report still names the mod
		/// (KMod.Manager); then runs the load audit. Called by the library's <c>OnAllModsLoaded</c>,
		/// the first one Klei calls.
		/// </summary>
		internal static void ApplyHosted(IReadOnlyList<Mod> mods)
		{
			if (hostApplied)
			{
				return;
			}
			hostApplied = true;
			hosting = false;
			try
			{
				var ops = new List<HostedOp>(hostedOps);
				hostedOps.Clear();
				ops.Sort((a, b) => a.Slot != b.Slot ? a.Slot.CompareTo(b.Slot) : a.Sequence.CompareTo(b.Sequence));

				var applied = new List<string>();
				var skipped = new Dictionary<string, int>(StringComparer.Ordinal);
				var owners = new HashSet<string>(StringComparer.Ordinal);
				foreach (var op in ops)
				{
					if (floorFailed.Contains(op.Assembly))
					{
						int n;
						skipped.TryGetValue(op.Assembly, out n);
						skipped[op.Assembly] = n + 1;
						continue;
					}
					if (!applied.Contains(op.Assembly))
					{
						applied.Add(op.Assembly);
					}
					owners.Add(op.Owner);
					try
					{
						op.Apply();
					}
					catch (Exception e)
					{
						FrameworkLog.Error("patch table: MISSING " + (op.Record != null ? op.Record.Id : op.Owner + ":" + op.Assembly) +
							": the host could not apply it: " + Inner(e).Message);
					}
				}
				foreach (var kv in skipped)
				{
					FrameworkLog.Error("patch table: HOST SKIP " + kv.Key + ": a version floor failed (VERSION SKEW above), so " +
						kv.Value + " queued patch registration(s) were not applied; the mod's other startup code still ran");
				}
				FrameworkLog.Info("patch table: host applied " + (ops.Count - SkippedCount(skipped)) + " queued registration(s) in order " +
					(applied.Count > 0 ? string.Join(" -> ", applied.ToArray()) : "(none)") +
					(skipped.Count > 0 ? "; skipped " + string.Join(", ", new List<string>(skipped.Keys).ToArray()) : ""));
				RefillPatchedMethods(mods, owners);
			}
			catch (Exception e)
			{
				// The host must never stop the game loading; what it could not apply is reported.
				FrameworkLog.Error("patch table: host apply failed: " + e);
			}
			RunAudit();
		}

		private static int SkippedCount(Dictionary<string, int> skipped)
		{
			int n = 0;
			foreach (var v in skipped.Values)
			{
				n += v;
			}
			return n;
		}

		private static void RefillPatchedMethods(IReadOnlyList<Mod> mods, HashSet<string> owners)
		{
			if (mods == null)
			{
				return;
			}
			foreach (var mod in mods)
			{
				var data = mod != null ? mod.loaded_mod_data : null;
				if (data == null || data.harmony == null || !owners.Contains(data.harmony.Id))
				{
					continue;
				}
				string id = data.harmony.Id;
				var list = new List<MethodBase>();
				foreach (var method in data.harmony.GetPatchedMethods())
				{
					var info = Harmony.GetPatchInfo(method);
					if (info != null && info.Owners.Contains(id))
					{
						list.Add(method);
					}
				}
				data.patched_methods = list;
			}
		}

		// The one rescan (a mod may patch after the dll pass, from OnAllModsLoaded or a lazy Install), then
		// the notice for every Harmony 2 owner warned so far and not yet in a notice.
		private static void AfterGameSpawn()
		{
			try
			{
				if (!rescanned)
				{
					rescanned = true;
					WarnHarmony2(CollectStrays());
					ReportUnrecorded(CollectStrays(RecordIds()));
				}
				PostHarmony2Notice();
			}
			catch (Exception e)
			{
				FrameworkLog.Warn("patch table: Harmony 2 rescan failed: " + e);
			}
		}

		private static void RunAudit()
		{
			if (audited)
			{
				return;
			}
			audited = true;
			// The Harmony 2 notice needs a game to post in, so its Game.OnSpawn
			// postfix (also the one rescan for patches made after the load) is declared here, at the audit site.
			Declare(OwnerOf(typeof(PatchTable).Assembly), typeof(Game), "OnSpawn", null,
				PatchKind.Postfix, typeof(PatchTable), nameof(AfterGameSpawn));
			try
			{
				Audit();
			}
			catch (Exception e)
			{
				// The audit reports; it must never stop the game loading.
				FrameworkLog.Warn("patch table: audit failed: " + e);
			}
		}

		// ------------------------------------------------------------- audit

		private sealed class Stray
		{
			internal string Owner;
			internal string Target;
			internal string Method;
			internal string Kind;
		}

		// Every patch on the shared state (both engines write it) whose owner is not one of the table's; or, given
		// the record ids, every patch whose owner IS one of the table's but that no record names (a mod's own
		// harmony.Patch/PatchAll under the id Klei handed it, which is neither STRAY nor record).
		private static List<Stray> CollectStrays(HashSet<string> recordIds = null)
		{
			var owners = new HashSet<string>(harmonies.Keys);
			var strays = new List<Stray>();
			foreach (var original in Harmony.GetAllPatchedMethods())
			{
				var info = Harmony.GetPatchInfo(original);
				if (info == null)
				{
					continue;
				}
				string target = (original.DeclaringType != null ? original.DeclaringType.FullName + "." : "") + original.Name;
				AddStrays(strays, owners, recordIds, target, "prefix", info.Prefixes);
				AddStrays(strays, owners, recordIds, target, "postfix", info.Postfixes);
				AddStrays(strays, owners, recordIds, target, "transpiler", info.Transpilers);
				AddStrays(strays, owners, recordIds, target, "finalizer", info.Finalizers);
			}
			return strays;
		}

		private static HashSet<string> RecordIds()
		{
			var ids = new HashSet<string>();
			foreach (var r in records)
			{
				ids.Add(r.Id);
			}
			return ids;
		}

		// One UNRECORDED line per table owner with patches no record names, each patch reported once per
		// process (the audit, then the Game.OnSpawn rescan). The framework's own two mods are reported apart: their
		// base.OnLoad PatchAll classes (LibraryMod, LoadOrderRepair) are the named follow-up set, one R5-FOLLOWUP
		// line per class, never a silent skip. Returns the number of
		// UNRECORDED patches newly found.
		private static int ReportUnrecorded(List<Stray> found)
		{
			var mods = ModsByStaticId();
			var byOwner = new Dictionary<string, List<Stray>>();
			var order = new List<string>();
			var followUps = new Dictionary<string, int>();
			var followUpOrder = new List<string>();
			int count = 0;
			foreach (var s in found)
			{
				if (!reportedUnrecorded.Add(s.Owner + ":" + s.Method))
				{
					continue;
				}
				if (IsFrameworkMod(s.Owner, mods))
				{
					int dot = s.Method.LastIndexOf('.');
					string key = s.Owner + " " + (dot > 0 ? s.Method.Substring(0, dot) : s.Method);
					int n;
					if (!followUps.TryGetValue(key, out n))
					{
						followUpOrder.Add(key);
					}
					followUps[key] = n + 1;
					continue;
				}
				List<Stray> list;
				if (!byOwner.TryGetValue(s.Owner, out list))
				{
					list = new List<Stray>();
					byOwner[s.Owner] = list;
					order.Add(s.Owner);
				}
				list.Add(s);
				count++;
			}
			foreach (var key in followUpOrder)
			{
				FrameworkLog.Info("patch table: R5-FOLLOWUP " + key + " " + followUps[key] +
					" patch(es) applied by base.OnLoad's PatchAll, not yet table records");
			}
			foreach (var owner in order)
			{
				var list = byOwner[owner];
				FrameworkLog.Warn("patch table: UNRECORDED " + owner + " " + list.Count +
					" patch(es) under a table owner's id that no record names, first " + list[0].Kind + " " +
					list[0].Method + " on " + list[0].Target);
			}
			return count;
		}

		private static void Audit()
		{
			var owners = new HashSet<string>(harmonies.Keys);
			var strays = CollectStrays();

			var byOwner = new Dictionary<string, List<Stray>>();
			var order = new List<string>();
			foreach (var s in strays)
			{
				List<Stray> list;
				if (!byOwner.TryGetValue(s.Owner, out list))
				{
					list = new List<Stray>();
					byOwner[s.Owner] = list;
					order.Add(s.Owner);
				}
				list.Add(s);
			}
			foreach (var owner in order)
			{
				var list = byOwner[owner];
				FrameworkLog.Info("patch table: STRAY " + owner + " " + list.Count + " patch(es) outside the table, first " +
					list[0].Kind + " on " + list[0].Target);
			}

			int missing = 0;
			foreach (var r in records)
			{
				if (!r.Applied && (r.Flags & PatchFlags.Lazy) == 0)
				{
					missing++;
				}
			}
			int unrecorded = ReportUnrecorded(CollectStrays(RecordIds()));
			FrameworkLog.Info("patch table: " + records.Count + " record(s) from " + owners.Count + " owner(s), " + missing +
				" missing, " + unrecorded + " unrecorded; " + strays.Count + " stray patch(es) from " + order.Count +
				" other owner(s); build " + KleiVersion.ChangeList);

			if (SaveMigrationHandler.IsDevInstall)
			{
				WriteJson(strays);
			}
			WarnHarmony2(strays);
		}

		// ------------------------------------------------------------- Harmony 2 mods

		// One warning per owner per process. A stray owner is a Harmony 2 patcher by construction: every
		// patch the table applies is under one of its own owners. The framework's own assemblies are skipped
		// (their remaining Install(Harmony) subsystems move to the table later).
		private static void WarnHarmony2(List<Stray> strays)
		{
			var mods = ModsByStaticId();
			foreach (var s in strays)
			{
				if (warned2x.Contains(s.Owner) || IsFramework(s.Owner, mods))
				{
					continue;
				}
				warned2x.Add(s.Owner);
				FrameworkLog.Warn("patch table: HARMONY2 " + Harmony2Line(s.Owner, mods) + " (first: " + s.Kind + " on " +
					s.Target + ")");
			}
		}

		private static void PostHarmony2Notice()
		{
			var fresh = new List<string>();
			foreach (var owner in warned2x)
			{
				if (noticed2x.Add(owner))
				{
					fresh.Add(owner);
				}
			}
			if (fresh.Count == 0 || NotificationManager.Instance == null)
			{
				return;
			}
			var mods = ModsByStaticId();
			var sb = new StringBuilder();
			foreach (var owner in fresh)
			{
				if (sb.Length > 0)
				{
					sb.Append("\n");
				}
				sb.Append(Harmony2Line(owner, mods));
			}
			string tooltip = sb.ToString();
			// Not a Messages type and no click focus: it never pauses and never opens a screen.
			NotificationManager.Instance.AddNotification(new Notification(
				"Mods on Harmony 2: " + fresh.Count, NotificationType.BadMinor, (list, data) => tooltip,
				expires: false, clear_on_click: true, show_dismiss_button: true));
		}

		private static string Harmony2Line(string owner, Dictionary<string, Mod> mods)
		{
			Mod mod;
			string name = mods.TryGetValue(owner, out mod) && mod.label.title != null && mod.label.title != owner
				? owner + " (" + mod.label.title + ")"
				: owner;
			return "Mod " + name + Harmony2Text;
		}

		// Klei gives each mod's Harmony instance the mod's staticID (Klei's KMod.Mod, through KMod.DLLLoader).
		private static Dictionary<string, Mod> ModsByStaticId()
		{
			var map = new Dictionary<string, Mod>();
			var manager = Global.Instance != null ? Global.Instance.modManager : null;
			if (manager == null)
			{
				return map;
			}
			foreach (var mod in manager.mods)
			{
				if (mod != null && mod.staticID != null && !map.ContainsKey(mod.staticID))
				{
					map[mod.staticID] = mod;
				}
			}
			return map;
		}

		private static bool IsFramework(string owner, Dictionary<string, Mod> mods)
		{
			return owner.StartsWith(OwnerPrefix, StringComparison.Ordinal) || IsFrameworkMod(owner, mods);
		}

		// The framework's own two mods, by the dlls Klei loaded for the owner's staticID.
		private static bool IsFrameworkMod(string owner, Dictionary<string, Mod> mods)
		{
			Mod mod;
			if (!mods.TryGetValue(owner, out mod) || mod.loaded_mod_data == null || mod.loaded_mod_data.dlls == null)
			{
				return false;
			}
			foreach (var dll in mod.loaded_mod_data.dlls)
			{
				string name = dll.GetName().Name;
				if (name == "OniFramework" || name == "OniFramework.Library")
				{
					return true;
				}
			}
			return false;
		}

		private static void AddStrays(List<Stray> strays, HashSet<string> owners, HashSet<string> recordIds, string target,
			string kind, IEnumerable<Patch> patches)
		{
			if (patches == null)
			{
				return;
			}
			foreach (var p in patches)
			{
				var m = p.PatchMethod;
				// The same name as PatchRecord.Method, so owner:method is a record's Id.
				string method = m != null ? (m.DeclaringType != null ? m.DeclaringType.FullName + "." : "") + m.Name : "?";
				if (recordIds == null ? owners.Contains(p.owner)
					: !owners.Contains(p.owner) || recordIds.Contains(p.owner + ":" + method))
				{
					continue;
				}
				strays.Add(new Stray
				{
					Owner = p.owner,
					Target = target,
					Kind = kind,
					Method = method
				});
			}
		}

		// ------------------------------------------------------------- attribute records

		private static void RecordAttributePatches(string owner, Harmony3 harmony, Assembly assembly)
		{
			var seen = new HashSet<MethodInfo>(declaredMethods);
			foreach (var r in records)
			{
				if (r.Owner == owner && r.Source == "attribute")
				{
					return; // registered twice: the first pass recorded them.
				}
			}
			foreach (var original in harmony.GetPatchedMethods())
			{
				var info = Harmony.GetPatchInfo(original);
				if (info == null)
				{
					continue;
				}
				AddAttributeRecords(owner, assembly, original, PatchKind.Prefix, info.Prefixes, seen);
				AddAttributeRecords(owner, assembly, original, PatchKind.Postfix, info.Postfixes, seen);
				AddAttributeRecords(owner, assembly, original, PatchKind.Transpiler, info.Transpilers, seen);
				AddAttributeRecords(owner, assembly, original, PatchKind.Finalizer, info.Finalizers, seen);
			}
		}

		private static void AddAttributeRecords(string owner, Assembly assembly, MethodBase original, PatchKind kind,
			IEnumerable<Patch> patches, HashSet<MethodInfo> seen)
		{
			if (patches == null)
			{
				return;
			}
			foreach (var p in patches)
			{
				var m = p.PatchMethod;
				if (p.owner != owner || m == null || m.DeclaringType == null || m.DeclaringType.Assembly != assembly ||
					!seen.Add(m))
				{
					continue;
				}
				var ps = original.GetParameters();
				var record = new PatchRecord
				{
					Owner = owner,
					TargetType = original.DeclaringType != null ? original.DeclaringType.FullName : "?",
					Member = original.Name,
					Args = Array.ConvertAll(ps, a => a.ParameterType.FullName ?? a.ParameterType.Name),
					MethodType = original.IsConstructor ? (original.IsStatic ? MethodType.StaticConstructor : MethodType.Constructor)
						: MethodType.Normal,
					Kind = kind,
					Method = m.DeclaringType.FullName + "." + m.Name,
					Priority = p.priority,
					Before = p.before != null && p.before.Length > 0 ? p.before : null,
					After = p.after != null && p.after.Length > 0 ? p.after : null,
					Source = "attribute",
					Applied = true
				};
				record.Id = owner + ":" + record.Method;
				records.Add(record);
			}
		}

		// ------------------------------------------------------------- helpers

		private static Harmony3 HarmonyFor(string owner)
		{
			Harmony3 h;
			if (!harmonies.TryGetValue(owner, out h))
			{
				h = new Harmony3(owner);
				harmonies[owner] = h;
			}
			return h;
		}

		private static MethodBase Resolve(Type type, string member, Type[] args, MethodType methodType)
		{
			switch (methodType)
			{
				// The member declared on the named type first; a base-class
				// member only as a fallback, with a WARN, so an override Klei removes cannot silently widen the patch
				// to every subclass (NotificationManager.OnPrefabInit -> KMonoBehaviour.OnPrefabInit).
				case MethodType.Normal:
					return Fallback(type, member, AccessTools.DeclaredMethod(type, member, args), () => AccessTools.Method(type, member, args));
				case MethodType.Getter:
					return Fallback(type, member, AccessTools.DeclaredPropertyGetter(type, member), () => AccessTools.PropertyGetter(type, member));
				case MethodType.Setter:
					return Fallback(type, member, AccessTools.DeclaredPropertySetter(type, member), () => AccessTools.PropertySetter(type, member));
				case MethodType.Constructor:
					return AccessTools.Constructor(type, args, false);
				case MethodType.StaticConstructor:
					return AccessTools.Constructor(type, args, true);
				default:
					return null;
			}
		}

		private static MethodBase Fallback(Type type, string member, MethodBase declared, Func<MethodBase> baseWalk)
		{
			if (declared != null)
			{
				return declared;
			}
			var found = baseWalk();
			if (found != null)
			{
				FrameworkLog.Warn("patch table: " + type.FullName + "." + member + " is not declared on " + type.Name +
					"; resolved on base " + (found.DeclaringType != null ? found.DeclaringType.FullName : "?") +
					", so the patch runs for every type that inherits it (check this target after a game update)");
			}
			return found;
		}

		private static string Describe(PatchRecord r)
		{
			return r.TargetType + "." + r.Member + (r.Args != null ? "(" + string.Join(", ", r.Args) + ")" : "");
		}

		private static Exception Inner(Exception e)
		{
			while (e.InnerException != null)
			{
				e = e.InnerException;
			}
			return e;
		}

		private static void WriteJson(List<Stray> strays)
		{
			string path;
			try
			{
				var root = Directory.GetParent(Application.dataPath);
				path = Path.Combine(Path.Combine(root.FullName, "DevData"), "patch-table.json");
			}
			catch (Exception e)
			{
				FrameworkLog.Warn("patch table: no DevData path for patch-table.json: " + e.Message);
				return;
			}
			var sb = new StringBuilder();
			sb.Append("{\n  \"build\": ").Append(KleiVersion.ChangeList).Append(",\n");
			sb.Append("  \"library\": ").Append(Q(LibraryVersion.Version)).Append(",\n");
			sb.Append("  \"records\": [");
			for (int i = 0; i < records.Count; i++)
			{
				var r = records[i];
				sb.Append(i == 0 ? "\n" : ",\n");
				sb.Append("    {\"id\": ").Append(Q(r.Id))
					.Append(", \"owner\": ").Append(Q(r.Owner))
					.Append(", \"target\": {\"type\": ").Append(Q(r.TargetType))
					.Append(", \"member\": ").Append(Q(r.Member))
					.Append(", \"args\": ").Append(QArray(r.Args))
					.Append(", \"methodType\": ").Append(Q(r.MethodType.ToString())).Append("}")
					.Append(", \"kind\": ").Append(Q(r.Kind.ToString().ToLowerInvariant()))
					.Append(", \"method\": ").Append(Q(r.Method))
					.Append(", \"priority\": ").Append(r.Priority)
					.Append(", \"before\": ").Append(QArray(r.Before))
					.Append(", \"after\": ").Append(QArray(r.After))
					.Append(", \"flags\": ").Append(Q(r.Flags.ToString()))
					.Append(", \"source\": ").Append(Q(r.Source))
					.Append(", \"applied\": ").Append(r.Applied ? "true" : "false")
					.Append("}");
			}
			sb.Append("\n  ],\n  \"strays\": [");
			for (int i = 0; i < strays.Count; i++)
			{
				var s = strays[i];
				sb.Append(i == 0 ? "\n" : ",\n");
				sb.Append("    {\"owner\": ").Append(Q(s.Owner))
					.Append(", \"target\": ").Append(Q(s.Target))
					.Append(", \"kind\": ").Append(Q(s.Kind))
					.Append(", \"method\": ").Append(Q(s.Method)).Append("}");
			}
			sb.Append("\n  ]\n}\n");
			try
			{
				File.WriteAllText(path, sb.ToString());
				FrameworkLog.Info("patch table: wrote " + path);
			}
			catch (Exception e)
			{
				FrameworkLog.Warn("patch table: could not write " + path + ": " + e.Message);
			}
		}

		private static string QArray(string[] values)
		{
			if (values == null)
			{
				return "null";
			}
			var parts = new string[values.Length];
			for (int i = 0; i < values.Length; i++)
			{
				parts[i] = Q(values[i]);
			}
			return "[" + string.Join(", ", parts) + "]";
		}

		private static string Q(string s)
		{
			if (s == null)
			{
				return "null";
			}
			var sb = new StringBuilder("\"");
			foreach (char c in s)
			{
				switch (c)
				{
					case '"': sb.Append("\\\""); break;
					case '\\': sb.Append("\\\\"); break;
					case '\n': sb.Append("\\n"); break;
					case '\r': sb.Append("\\r"); break;
					case '\t': sb.Append("\\t"); break;
					default:
						if (c < ' ')
						{
							sb.Append("\\u").Append(((int)c).ToString("x4"));
						}
						else
						{
							sb.Append(c);
						}
						break;
				}
			}
			return sb.Append('"').ToString();
		}
	}
}
