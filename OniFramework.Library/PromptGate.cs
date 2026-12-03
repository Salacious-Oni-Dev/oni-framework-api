using System;
using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace OniFramework
{
	/// <summary>Which of the three upstream points a prompt passed.</summary>
	public enum PromptKind
	{
		/// <summary>Entry point A: <c>Notifier.Add</c>, the one call every
		/// notification takes into the stack: status-item notifications, the Tutorial warnings, and
		/// every queued message's <c>MessageNotification</c> (from <c>NotificationScreen</c>).</summary>
		Notification,
		/// <summary>Entry point B: <c>Messenger.QueueMessage</c>, the queue
		/// the tutorial messages (from <c>Tutorial</c>), achievements and the other messages enter. A
		/// message suppressed here is never queued, never saved and never becomes a notification.</summary>
		Message,
		/// <summary>Entry point C: <c>KScreen.Activate</c>, every screen activation
		/// (<c>KScreenManager.StartScreen</c> and <c>activateOnSpawn</c> both end there).
		/// A suppressed screen loses its <c>KModalScreen</c> pause and is closed the next frame the way
		/// its own control would close it.</summary>
		Screen,
	}

	/// <summary>A rule's answer. The first <see cref="Suppress"/> wins; no rule, or only
	/// <see cref="Allow"/>, lets the prompt through.</summary>
	public enum PromptVerdict
	{
		Allow,
		Suppress,
		/// <summary>Let the prompt through and log it as one <c>[PromptGate]</c> line, so one run
		/// lists every prompt a start really shows.</summary>
		Audit,
	}

	/// <summary>
	/// What a rule sees of one prompt. Built once per prompt at its entry point and shared by every
	/// rule. The vanilla object is there too (<see cref="Notification"/>, <see cref="Message"/>,
	/// <see cref="Screen"/>) for a rule that needs more than the summary.
	/// </summary>
	public sealed class PromptDescriptor
	{
		public PromptKind Kind { get; internal set; }

		/// <summary>The vanilla class name: the notification's (<c>Notification</c>,
		/// <c>MessageNotification</c>, ...), the message's (<c>TutorialMessage</c>, ...) or the
		/// screen's (<c>VideoScreen</c>, <c>ConfirmDialogScreen</c>, ...).</summary>
		public string TypeName { get; internal set; }

		/// <summary>The notification's or message's own type (Tutorial, Bad, BadMinor, Good,
		/// Messages, ...); null for a screen.</summary>
		public NotificationType? NotificationType { get; internal set; }

		/// <summary>The title as the player would read it (<c>Notification.titleText</c>,
		/// <c>Message.GetTitle()</c>); empty for a screen (read the screen's own texts if needed).</summary>
		public string Title { get; internal set; }

		/// <summary>The object the prompt is about: the notifier's or click focus' GameObject.
		/// Null for a message and a screen.</summary>
		public GameObject Target { get; internal set; }

		/// <summary>The world of <see cref="Target"/>; else the active world in a running game;
		/// else -1 (main menu, loading).</summary>
		public int WorldId { get; internal set; }

		/// <summary>Screens only: true when a pointer click or key event is on the call stack, so the
		/// player opened the screen. Always false for notifications and messages, which no player
		/// action adds directly.</summary>
		public bool PlayerInput { get; internal set; }

		public Notification Notification { get; internal set; }

		/// <summary>The message at entry point B, and the message behind a <c>MessageNotification</c>
		/// at entry point A.</summary>
		public Message Message { get; internal set; }

		public KScreen Screen { get; internal set; }

		/// <summary><c>Tutorial.TutorialMessages</c> id when the message is a <c>TutorialMessage</c>.</summary>
		public Tutorial.TutorialMessages? TutorialId
		{
			get
			{
				var tm = Message as TutorialMessage;
				return tm != null ? tm.messageId : (Tutorial.TutorialMessages?)null;
			}
		}
	}

	/// <summary>One rule: a predicate over the descriptor. It must not throw; one that does is
	/// logged and counted as <see cref="PromptVerdict.Allow"/>.</summary>
	public delegate PromptVerdict PromptRule(PromptDescriptor prompt);

	/// <summary>
	/// THE PROMPT GATE. Every prompt the game raises on its own passes one of three
	/// upstream points (<see cref="PromptKind"/>); each point owns one Harmony patch and runs the
	/// registered rules from it. A rule suppresses, audits or allows. Promoted from DevMod's
	/// AutoDialogs, whose <c>KScreen.Activate</c> prefix and close logic moved here unchanged;
	/// DevMod is a consumer, and Mod 3's Mars rule another.
	///
	/// <b>NO RULE, NO PATCH.</b> The three patches go in at the first <see cref="Register"/>
	/// (<see cref="HookList{T}"/>, declared Lazy in the patch table). A mod list with no rule runs
	/// vanilla's three methods untouched.
	///
	/// <b>Vanilla has no per-save "tutorials off".</b> The only
	/// hide state is global, in <c>KPlayerPrefs</c> (<c>HideTutorial_*</c>, read by <c>Tutorial</c>), so
	/// setting it from a Mars start would hide the tutorials in the player's other colonies. The
	/// gate is the per-save answer.
	///
	/// <b>LOG.</b> Each suppressed or audited prompt writes one line,
	/// <c>[PromptGate] kind type "title" target world verdict rule</c>, at most
	/// <see cref="LogCapPerKey"/> times per (kind, type, title, verdict) per launch.
	/// </summary>
	public static class PromptGate
	{
		/// <summary>The most log lines one (kind, type, title, verdict) writes per launch.</summary>
		public const int LogCapPerKey = 20;

		private static readonly HookList<PromptRule> rules = new HookList<PromptRule>("PromptGate", Install);
		private static readonly Dictionary<string, int> logged = new Dictionary<string, int>();
		private static Host host;
		private static bool closing;

		/// <summary>Adds a rule. Rules run in registration order (mod-list order when each mod
		/// registers from its <c>OnLoad</c>). The first call installs the three patches.</summary>
		public static void Register(PromptRule rule)
		{
			rules.Add(rule);
		}

		public static void Unregister(PromptRule rule)
		{
			rules.Remove(rule);
		}

		/// <summary>Runs the rules over a descriptor, as the entry points do. For a mod that raises a
		/// prompt through a path of its own and wants the same answer.</summary>
		public static PromptVerdict Evaluate(PromptDescriptor prompt)
		{
			PromptRule decider;
			return Decide(prompt, out decider);
		}

		private static void Install(Harmony unused)
		{
			string owner = PatchTable.OwnerOf(typeof(PromptGate).Assembly);
			var go = new GameObject("OniFramework.PromptGate");
			UnityEngine.Object.DontDestroyOnLoad(go);
			host = go.AddComponent<Host>();
			PatchTable.Declare(owner, typeof(Notifier), nameof(Notifier.Add), null,
				PatchKind.Prefix, typeof(PromptGate), nameof(NotifierAddPrefix), PatchFlags.Lazy);
			PatchTable.Declare(owner, typeof(Messenger), nameof(Messenger.QueueMessage), null,
				PatchKind.Prefix, typeof(PromptGate), nameof(QueueMessagePrefix), PatchFlags.Lazy);
			PatchTable.Declare(owner, typeof(KScreen), nameof(KScreen.Activate), null,
				PatchKind.Prefix, typeof(PromptGate), nameof(ActivatePrefix), PatchFlags.Lazy);
			FrameworkLog.Info("PromptGate: armed (Notifier.Add, Messenger.QueueMessage, KScreen.Activate).");
		}

		// ------------------------------------------------------------------ the rules

		private static PromptVerdict Decide(PromptDescriptor prompt, out PromptRule decider)
		{
			decider = null;
			PromptVerdict result = PromptVerdict.Allow;
			foreach (PromptRule rule in rules.Handlers)
			{
				PromptVerdict v;
				try
				{
					v = rule(prompt);
				}
				catch (Exception e)
				{
					rules.Fail(rule, e);
					continue;
				}
				if (v == PromptVerdict.Suppress)
				{
					decider = rule;
					return v;
				}
				if (v == PromptVerdict.Audit && result == PromptVerdict.Allow)
				{
					decider = rule;
					result = v;
				}
			}
			return result;
		}

		/// <summary>Runs the rules and logs a Suppress or Audit; true when the prompt is suppressed.</summary>
		private static bool Suppressed(PromptDescriptor prompt)
		{
			PromptRule decider;
			PromptVerdict v = Decide(prompt, out decider);
			if (v != PromptVerdict.Allow)
			{
				Log(prompt, v, decider);
			}
			return v == PromptVerdict.Suppress;
		}

		private static void Log(PromptDescriptor p, PromptVerdict v, PromptRule decider)
		{
			string key = p.Kind + "|" + p.TypeName + "|" + p.Title + "|" + v;
			int n;
			logged.TryGetValue(key, out n);
			if (n >= LogCapPerKey)
			{
				return;
			}
			logged[key] = n + 1;
			// Not GameObject.PrefabID(): it NREs on a target with no KPrefabID (KPrefabIDExtensions), and a
			// MessageNotification's target is the Notifier's own UI object. Thrown from the prefix, that dropped the
			// notification itself (the notification was never added).
			KPrefabID kpid = p.Target != null ? p.Target.GetComponent<KPrefabID>() : null;
			string target = kpid != null ? kpid.PrefabID().Name : p.Target != null ? p.Target.name : "-";
			string type = p.NotificationType.HasValue ? p.TypeName + "/" + p.NotificationType.Value : p.TypeName;
			if (p.TutorialId.HasValue)
			{
				type += "/" + p.TutorialId.Value;
			}
			string rule = decider != null ? decider.Method.DeclaringType?.Name + "." + decider.Method.Name : "-";
			FrameworkLog.Info("[PromptGate] " + p.Kind + " " + type + " \"" + Trim(p.Title) + "\" target=" + target
				+ " world=" + p.WorldId + " verdict=" + v + " rule=" + rule
				+ (n + 1 == LogCapPerKey ? " (last line for this key)" : ""));
		}

		private static string Trim(string s)
		{
			if (string.IsNullOrEmpty(s))
			{
				return "";
			}
			s = s.Replace('\n', ' ');
			return s.Length > 80 ? s.Substring(0, 80) : s;
		}

		private static int ActiveWorld()
		{
			return ClusterManager.Instance != null ? ClusterManager.Instance.activeWorldId : -1;
		}

		// ------------------------------------------------------------------ entry point A: notifications

		private static bool NotifierAddPrefix(Notifier __instance, Notification notification)
		{
			// Only the first add of a notification enters the stack (Notifier.Add); a re-add of one
			// already in it only refreshes its time. A null one is vanilla's to report.
			if (notification == null || notification.Notifier != null || __instance == null)
			{
				return true;
			}
			GameObject target = notification.clickFocus != null ? notification.clickFocus.gameObject : __instance.gameObject;
			var mn = notification as MessageNotification;
			var d = new PromptDescriptor
			{
				Kind = PromptKind.Notification,
				TypeName = notification.GetType().Name,
				NotificationType = notification.Type,
				Title = notification.titleText,
				Target = target,
				WorldId = target != null ? target.GetMyWorldId() : ActiveWorld(),
				Notification = notification,
				Message = mn != null ? mn.message : null,
			};
			return !Suppressed(d);
		}

		// ------------------------------------------------------------------ entry point B: messages

		private static bool QueueMessagePrefix(Message message)
		{
			if (message == null)
			{
				return true;
			}
			string title;
			NotificationType type;
			try
			{
				title = message.GetTitle();
				type = message.GetMessageType();
			}
			catch (Exception)
			{
				title = "";
				type = global::NotificationType.Messages;
			}
			var d = new PromptDescriptor
			{
				Kind = PromptKind.Message,
				TypeName = message.GetType().Name,
				NotificationType = type,
				Title = title,
				WorldId = ActiveWorld(),
				Message = message,
			};
			return !Suppressed(d);
		}

		// ------------------------------------------------------------------ entry point C: screens
		// From DevMod's AutoDialogs, moved as is.

		private static void ActivatePrefix(KScreen __instance)
		{
			if (__instance == null || host == null)
			{
				return;
			}
			var d = new PromptDescriptor
			{
				Kind = PromptKind.Screen,
				TypeName = __instance.GetType().Name,
				Title = "",
				WorldId = ActiveWorld(),
				// A screen opened while the gate is closing another (a follow-up confirm) counts as
				// auto-opened, as AutoDialogs' `closing ||` did.
				PlayerInput = !closing && InputOnStack(),
				Screen = __instance,
			};
			if (!Suppressed(d))
			{
				return;
			}
			var modal = __instance as KModalScreen;
			if (modal != null)
			{
				modal.pause = false;
			}
			host.StartCoroutine(CloseNextFrame(__instance, d.TypeName));
		}

		private static IEnumerator CloseNextFrame(KScreen screen, string type)
		{
			yield return null;
			if (screen == null || !screen.IsActive())
			{
				yield break;
			}
			FrameworkLog.Info("[PromptGate] screen closed: " + type + " \"" + ScreenTitle(screen) + "\"");
			closing = true;
			try
			{
				Close(screen);
			}
			catch (Exception e)
			{
				FrameworkLog.Warn("[PromptGate] screen close failed for " + type + ": " + e.Message);
			}
			finally
			{
				closing = false;
			}
		}

		// Close the way the screen's own control would.
		private static void Close(KScreen screen)
		{
			switch (screen)
			{
				case ConfirmDialogScreen confirm:
					if (Traverse.Create(confirm).Field("cancelAction").GetValue() != null)
					{
						confirm.OnSelect_CANCEL();
					}
					else
					{
						confirm.OnSelect_OK();
					}
					return;
				case EventInfoScreen ev:
					foreach (var b in ev.GetComponentsInChildren<KButton>())
					{
						if (b.isInteractable && b.gameObject.name.StartsWith("Option: "))
						{
							b.SignalClick(KKeyCode.Mouse0);
							return;
						}
					}
					ev.Deactivate();
					return;
				case StoryMessageScreen story:
					var button = Traverse.Create(story).Field("button").GetValue<KButton>();
					if (button != null)
					{
						button.SignalClick(KKeyCode.Mouse0);
					}
					else
					{
						story.Deactivate();
					}
					return;
				case VideoScreen video:
					video.Stop();
					return;
				default:
					screen.Deactivate();
					return;
			}
		}

		/// <summary>The first non-empty text on the screen, for the log.</summary>
		public static string ScreenTitle(KScreen screen)
		{
			if (screen == null)
			{
				return "";
			}
			foreach (var t in screen.GetComponentsInChildren<LocText>(true))
			{
				if (!string.IsNullOrEmpty(t.text))
				{
					return t.text.Length > 80 ? t.text.Substring(0, 80) : t.text;
				}
			}
			return "";
		}

		// A screen opened by the player has its input event on the stack: a pointer click (Unity
		// EventSystems, KButton/MultiToggle/KToggle) or a key (KInputHandler -> KScreen.OnKeyDown).
		private static bool InputOnStack()
		{
			foreach (var f in new System.Diagnostics.StackTrace(2, false).GetFrames() ?? Array.Empty<System.Diagnostics.StackFrame>())
			{
				var m = f.GetMethod();
				if (m == null)
				{
					continue;
				}
				string n = m.Name;
				if (n == "OnPointerClick" || n == "OnPointerDown" || n == "OnPointerUp" || n == "SignalClick"
					|| n == "OnKeyDown" || n == "OnKeyUp")
				{
					return true;
				}
				string t = m.DeclaringType?.FullName;
				if (t == "UnityEngine.EventSystems.ExecuteEvents" || t == "KInputHandler")
				{
					return true;
				}
			}
			return false;
		}

		private class Host : MonoBehaviour
		{
		}
	}
}
