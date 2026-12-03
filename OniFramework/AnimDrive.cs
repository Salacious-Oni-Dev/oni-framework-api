using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace OniFramework.Kanim2
{
	/// <summary>
	/// Sim-driven kanim time. A kanim2 anim marked <c>drive: sim</c> (<c>Kanim2Anim.Drive</c>)
	/// keeps its time on the sim's 1/60 s sub-tick instead of on render frames, visible or not, so its completion
	/// (<c>TriggerStop</c> -&gt; AnimQueueComplete, <c>onAnimComplete</c>) and its loop <c>AnimEnter</c> fire inside the
	/// sim step. Ported from the multiplayer mod's W2a AnimDrive (OniMultiplayer/AnimDrive.cs, mp-showcase 776ca3a)
	/// with membership made data-driven; SimClock, LockClock and the listener tables are not ported.
	///
	/// <para><b>Membership.</b> A <c>KBatchedAnimController</c> joins in the <c>StartQueuedAnim</c> call
	/// (every Play / Queue / queue advance) that makes a driven anim its
	/// <c>curAnim</c>, and leaves in the one that makes any other anim current. Both happen in the call that started
	/// the anim, so no render frame lies between a state's PlayAnim and the join. Destroyed controllers are dropped at
	/// step start.</para>
	///
	/// <para><b>Step.</b> A postfix on <c>StateMachineUpdater.AdvanceOneSimSubTick</c> (called once per 1/60 s sub-tick
	/// from Game.SimEveryTick; none while paused) walks the members in (KPrefabID.InstanceID, FNV-1a of the
	/// transform path below the entity, join sequence) order and does the time half of
	/// <c>KBatchedAnimController.UpdateAnim</c>: elapsed += 1/60 x playSpeed; a Once anim past numFrames / frameRate
	/// (GetDuration) gets <c>TriggerStop</c>; a Loop anim on frame 0 gets <c>AnimEnter</c>.
	/// Joins during the walk take effect from the next sub-tick.</para>
	///
	/// <para><b>Render.</b> For a member, <c>UpdateAnim</c> runs with dt = 0 (it still picks the frame, marks the batch
	/// dirty and resyncs the event timeline); a <c>TriggerStop</c> or
	/// <c>AnimEnter</c> reached from that render call is skipped, and so is a member's stop that
	/// <c>AnimEventManager.Update</c> fires from its own render-timed timeline.</para>
	///
	/// <para><b>Vanilla by construction.</b> Nothing is patched until the loader loads a <c>drive: sim</c> anim; the six
	/// patches are lazy PatchTable records. Against vanilla, a driven anim keeps time offscreen (vanilla freezes a
	/// non-OffscreenUpdate anim) and follows the sim's 0.2 s frame clamp
	/// in Game.SimEveryTick; pause and game speed act on it as on vanilla time.</para>
	/// </summary>
	public static class AnimDrive
	{
		/// <summary>The sub-tick length, Game.cs's 1/60 s step.</summary>
		public const float StepDt = 1f / 60f;

		/// <summary>Controllers currently driven.</summary>
		public static int Members => members.Count;

		/// <summary>The most controllers driven at once.</summary>
		public static int MaxMembers { get; private set; }

		/// <summary>Joins since the process started.</summary>
		public static long Joined { get; private set; }

		/// <summary>Leaves (another anim started, or the controller was destroyed).</summary>
		public static long Left { get; private set; }

		/// <summary>Sub-tick advances of a member's time.</summary>
		public static long Advances { get; private set; }

		/// <summary>Sub-ticks (StateMachineUpdater.AdvanceOneSimSubTick calls) seen since the patches went in.</summary>
		public static long Steps { get; private set; }

		/// <summary>Once-anim completions fired in the step.</summary>
		public static long StopsInStep { get; private set; }

		/// <summary>Loop frame-0 AnimEnter calls fired in the step.</summary>
		public static long EntersInStep { get; private set; }

		/// <summary>A member's TriggerStop reached from its own render UpdateAnim, skipped.</summary>
		public static long RenderStopsSkipped { get; private set; }

		/// <summary>A member's AnimEnter reached from its own render UpdateAnim, skipped.</summary>
		public static long RenderEntersSkipped { get; private set; }

		/// <summary>A member's TriggerStop fired by AnimEventManager.Update on render, skipped.</summary>
		public static long AemStopsSkipped { get; private set; }

		/// <summary>Driven anims the loader registered: (KAnimFile name, anim name) pairs.</summary>
		public static int DrivenAnims { get; private set; }

		/// <summary>True while the sim sub-tick step walks the members: a frame event handler, an
		/// AnimEnter or a TriggerStop reached from the step sees true.</summary>
		public static bool InStep => inStep;

		/// <summary>True when <paramref name="controller"/> is driven by the sim step now.</summary>
		public static bool IsDriven(KBatchedAnimController controller)
		{
			return controller != null && members.ContainsKey(controller);
		}

		/// <summary>One line with every counter, for logs and canaries.</summary>
		public static string Summary()
		{
			return "animdrive(anims=" + DrivenAnims + " installed=" + (installed ? "yes" : "no") + " members=" + members.Count +
				" max=" + MaxMembers + " joined=" + Joined + " left=" + Left + " steps=" + Steps + " advances=" + Advances +
				" stops=" + StopsInStep + " enters=" + EntersInStep + " renderStopsSkipped=" + RenderStopsSkipped +
				" renderEntersSkipped=" + RenderEntersSkipped + " aemStopsSkipped=" + AemStopsSkipped + ")";
		}

		private sealed class Member
		{
			public KBatchedAnimController Kbac;
			public int PrefabId;
			public uint PathHash;
			public long Seq;

			// True from a (re)start until the first advance, so that advance counts from frame -1
			// (Klei's PlayAnim) and fires a frame-0 event.
			public bool Fresh = true;

			// The events of EvAnim (resolved when curAnim changes).
			public KAnim.Anim EvAnim;

			public Kanim2FrameEvent[] Evs;
		}

		// KAnimFile name -> hashes of its driven anim names (KAnim.Anim.hash = the anim name, as KGlobalAnimParser sets it).
		private static readonly Dictionary<string, HashSet<int>> byFileName = new Dictionary<string, HashSet<int>>();
		// The same, resolved per KAnimFileData on first sight (null = no driven anim in that file).
		private static readonly Dictionary<KAnimFileData, HashSet<int>> byData = new Dictionary<KAnimFileData, HashSet<int>>();
		private static readonly Dictionary<KBatchedAnimController, Member> members =
			new Dictionary<KBatchedAnimController, Member>();
		private static readonly List<Member> order = new List<Member>();
		private static readonly List<KBatchedAnimController> leaving = new List<KBatchedAnimController>();
		private static bool orderDirty;
		private static long seq;
		private static bool installed;
		private static bool inStep;
		private static bool inAem;
		private static KBatchedAnimController renderUpdating;

		private static AccessTools.FieldRef<KAnimControllerBase, float> elapsed;
		private static AccessTools.FieldRef<KAnimControllerBase, float> playSpeed;
		private static AccessTools.FieldRef<KAnimControllerBase, bool> stopped;
		private static AccessTools.FieldRef<KAnimControllerBase, KAnim.PlayMode> mode;
		private static AccessTools.FieldRef<KAnimControllerBase, KAnim.Anim> curAnim;
		private static Action<KAnimControllerBase, HashedString> animEnter;

		private static readonly Comparison<Member> ByKey = (a, b) =>
		{
			int c = a.PrefabId.CompareTo(b.PrefabId);
			if (c != 0)
			{
				return c;
			}
			c = a.PathHash.CompareTo(b.PathHash);
			return c != 0 ? c : a.Seq.CompareTo(b.Seq);
		};

		/// <summary>Called by <see cref="Kanim2Loader"/> for each <c>drive: sim</c> anim of a kanim it registered.</summary>
		internal static void AddAnim(string fileName, string animName)
		{
			if (!byFileName.TryGetValue(fileName, out HashSet<int> set))
			{
				set = new HashSet<int>();
				byFileName[fileName] = set;
			}
			if (set.Add(new HashedString(animName).HashValue))
			{
				DrivenAnims++;
			}
			byData.Clear();
			Install();
		}

		private static void Install()
		{
			if (installed)
			{
				return;
			}
			installed = true;
			try
			{
				elapsed = AccessTools.FieldRefAccess<KAnimControllerBase, float>("elapsedTime");
				playSpeed = AccessTools.FieldRefAccess<KAnimControllerBase, float>("playSpeed");
				stopped = AccessTools.FieldRefAccess<KAnimControllerBase, bool>("stopped");
				mode = AccessTools.FieldRefAccess<KAnimControllerBase, KAnim.PlayMode>("mode");
				curAnim = AccessTools.FieldRefAccess<KAnimControllerBase, KAnim.Anim>("curAnim");
				MethodInfo enter = AccessTools.Method(typeof(KAnimControllerBase), "AnimEnter");
				animEnter = AccessTools.MethodDelegate<Action<KAnimControllerBase, HashedString>>(enter);
			}
			catch (Exception e)
			{
				FrameworkLog.Error("KANIM2-ERROR AnimDrive: a KAnimControllerBase member does not resolve (" + e.Message +
					"); drive: sim anims run on render time");
				return;
			}
			string owner = PatchTable.OwnerOf(typeof(AnimDrive).Assembly);
			bool ok = PatchTable.Declare(owner, typeof(KAnimControllerBase), "StartQueuedAnim", null, PatchKind.Postfix,
				typeof(AnimDrive), nameof(StartQueuedAnimPostfix), PatchFlags.Lazy);
			ok &= PatchTable.Declare(owner, typeof(StateMachineUpdater), nameof(StateMachineUpdater.AdvanceOneSimSubTick), null,
				PatchKind.Postfix, typeof(AnimDrive), nameof(SubTickPostfix), PatchFlags.Lazy);
			ok &= PatchTable.Declare(owner, typeof(KBatchedAnimController), nameof(KBatchedAnimController.UpdateAnim), null,
				PatchKind.Prefix, typeof(AnimDrive), nameof(UpdateAnimPrefix), PatchFlags.Lazy);
			ok &= PatchTable.Declare(owner, typeof(KBatchedAnimController), nameof(KBatchedAnimController.UpdateAnim), null,
				PatchKind.Postfix, typeof(AnimDrive), nameof(UpdateAnimPostfix), PatchFlags.Lazy);
			ok &= PatchTable.Declare(owner, typeof(KBatchedAnimController), nameof(KBatchedAnimController.TriggerStop), null,
				PatchKind.Prefix, typeof(AnimDrive), nameof(TriggerStopPrefix), PatchFlags.Lazy);
			ok &= PatchTable.Declare(owner, typeof(KAnimControllerBase), "AnimEnter", null, PatchKind.Prefix,
				typeof(AnimDrive), nameof(AnimEnterPrefix), PatchFlags.Lazy);
			ok &= PatchTable.Declare(owner, typeof(AnimEventManager), nameof(AnimEventManager.Update), Type.EmptyTypes,
				PatchKind.Prefix, typeof(AnimDrive), nameof(AemPrefix), PatchFlags.Lazy);
			ok &= PatchTable.Declare(owner, typeof(AnimEventManager), nameof(AnimEventManager.Update), Type.EmptyTypes,
				PatchKind.Finalizer, typeof(AnimDrive), nameof(AemFinalizer), PatchFlags.Lazy);
			if (!ok)
			{
				FrameworkLog.Error("KANIM2-ERROR AnimDrive: a patch did not apply (patch table MISSING above); drive: sim " +
					"anims may run on render time");
			}
		}

		private static bool IsDrivenAnim(KAnim.Anim anim)
		{
			KAnimFileData data = anim.animFile;
			if (data == null)
			{
				return false;
			}
			if (!byData.TryGetValue(data, out HashSet<int> set))
			{
				byFileName.TryGetValue(data.name ?? "", out set);
				byData[data] = set;
			}
			return set != null && set.Contains(anim.hash.HashValue);
		}

		// ------------------------------------------------------------------ membership

		// Not attributed: lazy PatchTable record, applied only once a drive: sim anim is loaded.
		private static void StartQueuedAnimPostfix(KAnimControllerBase __instance)
		{
			if (!(__instance is KBatchedAnimController kbac))
			{
				return;
			}
			KAnim.Anim anim = curAnim(kbac);
			bool driven = anim != null && !stopped(kbac) && IsDrivenAnim(anim);
			bool member = members.ContainsKey(kbac);
			if (driven && !member)
			{
				Join(kbac);
			}
			else if (driven)
			{
				// A new Play / Queue advance on a member: Klei restarts the event timeline at -1 (PlayAnim).
				members[kbac].Fresh = true;
			}
			else if (!driven && member)
			{
				members.Remove(kbac);
				Left++;
				orderDirty = true;
			}
		}

		private static void Join(KBatchedAnimController kbac)
		{
			KPrefabID prefab = kbac.GetComponentInParent<KPrefabID>();
			members[kbac] = new Member
			{
				Kbac = kbac,
				PrefabId = prefab != null ? prefab.InstanceID : 0,
				PathHash = PathHash(kbac.transform, prefab != null ? prefab.transform : null),
				Seq = ++seq,
			};
			orderDirty = true;
			Joined++;
			if (members.Count > MaxMembers)
			{
				MaxMembers = members.Count;
			}
		}

		/// <summary>FNV-1a over the object names from the controller up to the entity root.</summary>
		private static uint PathHash(UnityEngine.Transform t, UnityEngine.Transform root)
		{
			uint h = 2166136261;
			while (t != null)
			{
				foreach (char ch in t.name)
				{
					h = (h ^ ch) * 16777619;
				}
				h = (h ^ '/') * 16777619;
				if (t == root)
				{
					break;
				}
				t = t.parent;
			}
			return h;
		}

		// ------------------------------------------------------------------ the step

		private static void SubTickPostfix()
		{
			Steps++;
			if (members.Count == 0)
			{
				return;
			}
			leaving.Clear();
			foreach (KeyValuePair<KBatchedAnimController, Member> e in members)
			{
				if (e.Key == null)
				{
					leaving.Add(e.Key);
				}
			}
			if (leaving.Count > 0)
			{
				foreach (KBatchedAnimController k in leaving)
				{
					members.Remove(k);
				}
				Left += leaving.Count;
				orderDirty = true;
			}
			if (orderDirty)
			{
				order.Clear();
				order.AddRange(members.Values);
				order.Sort(ByKey);
				orderDirty = false;
			}
			inStep = true;
			try
			{
				// order is the snapshot: a join during the walk sets orderDirty for the next sub-tick; a controller that
				// left during the walk (another member's completion started a render anim on it) is not advanced.
				for (int i = 0; i < order.Count; i++)
				{
					KBatchedAnimController k = order[i].Kbac;
					if (k != null && members.TryGetValue(k, out Member m) && ReferenceEquals(m, order[i]))
					{
						Advance(k, m);
					}
				}
			}
			finally
			{
				inStep = false;
			}
		}

		/// <summary>One sub-tick of a controller's time: the time half of vanilla UpdateAnim (MP AnimDrive.Advance).</summary>
		private static void Advance(KBatchedAnimController k, Member mb)
		{
			if (!k.IsActive() || !k.batchGroupID.IsValid || k.batchGroupID == KAnimBatchManager.NO_BATCH)
			{
				return;
			}
			KAnim.Anim anim = curAnim(k);
			KAnim.PlayMode m = mode(k);
			if (stopped(k) || anim == null || m == KAnim.PlayMode.Paused)
			{
				return;
			}
			float before = elapsed(k);
			float t = before + StepDt * playSpeed(k);
			elapsed(k) = t;
			Advances++;
			// Frame events crossed by this advance, before the AnimEnter / TriggerStop tail (Klei's
			// order in AnimEventManager.Update). prev comes from the time, not a stored frame, so a frame
			// scrub between steps fires nothing (as a vanilla SetElapsedTime resync).
			if (!ReferenceEquals(mb.EvAnim, anim))
			{
				mb.EvAnim = anim;
				mb.Evs = Kanim2Events.For(anim);
			}
			bool fresh = mb.Fresh;
			mb.Fresh = false;
			if (mb.Evs.Length > 0)
			{
				int prev = fresh ? -1 : anim.GetFrameIdx(m, before);
				Kanim2Events.Fire(k.gameObject, mb.Evs, prev, anim.GetFrameIdx(m, t), Steps);
				if (k == null || stopped(k) || !ReferenceEquals(curAnim(k), anim))
				{
					// A handler played another anim (or stopped this one): that call owns the controller now.
					return;
				}
			}
			if (m == KAnim.PlayMode.Loop)
			{
				if (anim.GetFrameIdx(m, t) == 0)
				{
					EntersInStep++;
					animEnter(k, anim.hash);
				}
				return;
			}
			// GetDuration's arithmetic exactly (no guard: a 0 frame rate behaves as in vanilla).
			float duration = (float)anim.numFrames / anim.frameRate;
			if (t > duration)
			{
				StopsInStep++;
				k.TriggerStop();
			}
		}

		// ------------------------------------------------------------------ render

		private static void UpdateAnimPrefix(KBatchedAnimController __instance, ref float dt)
		{
			if (members.ContainsKey(__instance))
			{
				dt = 0f;
				renderUpdating = __instance;
			}
		}

		private static void UpdateAnimPostfix(KBatchedAnimController __instance)
		{
			if (ReferenceEquals(renderUpdating, __instance))
			{
				renderUpdating = null;
			}
		}

		private static bool TriggerStopPrefix(KBatchedAnimController __instance)
		{
			if (inStep)
			{
				return true;
			}
			if (renderUpdating != null && ReferenceEquals(renderUpdating, __instance))
			{
				RenderStopsSkipped++;
				return false;
			}
			if (inAem && members.ContainsKey(__instance))
			{
				AemStopsSkipped++;
				return false;
			}
			return true;
		}

		private static bool AnimEnterPrefix(KAnimControllerBase __instance)
		{
			if (!inStep && renderUpdating != null && ReferenceEquals(renderUpdating, __instance))
			{
				RenderEntersSkipped++;
				return false;
			}
			return true;
		}

		private static void AemPrefix()
		{
			inAem = true;
		}

		private static Exception AemFinalizer(Exception __exception)
		{
			inAem = false;
			return __exception;
		}
	}
}
