using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace OniFramework.Kanim2
{
	/// <summary>
	/// One declared frame event of a kanim2 anim. Built once when the file loads and passed as the
	/// data of every fire, so firing allocates nothing; treat it as read-only. The controller that fired it is the
	/// GameObject the subscriber subscribed on.
	/// </summary>
	public sealed class Kanim2FrameEvent
	{
		/// <summary>The event name as written in the file.</summary>
		public string Name { get; }

		/// <summary>HashedString(Name).HashValue.</summary>
		public int NameHash { get; }

		/// <summary>The KAnimFile name (the loader key).</summary>
		public string File { get; }

		/// <summary>The anim name.</summary>
		public string Anim { get; }

		/// <summary>The built frame index (after repeat: expansion) the event sits on.</summary>
		public int Frame { get; }

		/// <summary>The payload: key and text, in file order.</summary>
		public IReadOnlyList<KeyValuePair<string, string>> Payload { get; }

		private readonly Kanim2Payload[] raw;

		internal Kanim2FrameEvent(string file, string anim, Kanim2Event ev)
		{
			Name = ev.Name;
			NameHash = new HashedString(ev.Name).HashValue;
			File = file;
			Anim = anim;
			Frame = ev.Frame;
			raw = ev.Payload.ToArray();
			var list = new List<KeyValuePair<string, string>>(raw.Length);
			foreach (Kanim2Payload p in raw)
			{
				list.Add(new KeyValuePair<string, string>(p.Key, p.Text));
			}
			Payload = list.AsReadOnly();
		}

		private Kanim2Payload Find(string key)
		{
			for (int i = 0; i < raw.Length; i++)
			{
				if (string.Equals(raw[i].Key, key, StringComparison.Ordinal))
				{
					return raw[i];
				}
			}
			return null;
		}

		/// <summary>The payload value under <paramref name="key"/> as a number; <paramref name="def"/> when absent,
		/// quoted or not a number.</summary>
		public float Number(string key, float def = 0f)
		{
			Kanim2Payload p = Find(key);
			return p != null && p.IsNumber(out float v) ? v : def;
		}

		/// <summary>The payload value under <paramref name="key"/> as written (numbers and flags included); null when
		/// absent.</summary>
		public string Text(string key)
		{
			return Find(key)?.Text;
		}

		/// <summary>The payload value under <paramref name="key"/> as true / false; <paramref name="def"/> when absent,
		/// quoted or neither.</summary>
		public bool Flag(string key, bool def = false)
		{
			Kanim2Payload p = Find(key);
			return p != null && p.IsFlag(out bool v) ? v : def;
		}

		public override string ToString()
		{
			return File + "." + Anim + "@" + Frame.ToString(CultureInfo.InvariantCulture) + " " + Name;
		}
	}

	/// <summary>
	/// Frame events out. An event declared in a
	/// kanim2 anim's <c>events:</c> fires when the anim's time crosses its frame, and only on the sim sub-tick: inside
	/// <see cref="AnimDrive"/>'s step, so only for <c>drive: sim</c> anims (a render anim's events are not fired; the
	/// loader logs one KANIM2-WARN per such anim). The crossing rule is Klei's AnimEvent.Play, a
	/// fresh play counts from frame -1 (as in Klei's AnimEventManager), and events fire before the same step's
	/// AnimEnter / TriggerStop.
	///
	/// <para>Delivery is Klei's EventSystem: <c>controllerGameObject.Trigger(FrameEvent, Kanim2FrameEvent)</c>. Building
	/// code subscribes with <see cref="Subscribe"/> (filters by name) or with its own Subscribe on <see cref="FrameEvent"/>
	/// (every event of that controller).</para>
	/// </summary>
	public static class Kanim2Events
	{
		/// <summary>The EventSystem hash every frame event is triggered with (HashedString("Kanim2FrameEvent")).</summary>
		public static readonly int FrameEvent = new HashedString("Kanim2FrameEvent").HashValue;

		/// <summary>Events registered by the loader (driven anims only), current generation.</summary>
		public static int Declared { get; private set; }

		/// <summary>Events fired since the process started.</summary>
		public static long Fired { get; private set; }

		/// <summary>The most events fired in one sim sub-tick.</summary>
		public static int FiredMax { get; private set; }

		private static readonly Kanim2FrameEvent[] None = new Kanim2FrameEvent[0];

		// (KAnimFile name, anim name hash) -> its events in declared order. Replaced per anim on a (re)load.
		private static readonly Dictionary<string, Dictionary<int, Kanim2FrameEvent[]>> byFile =
			new Dictionary<string, Dictionary<int, Kanim2FrameEvent[]>>();

		private static long stepSeen = -1;
		private static int firedThisStep;

		/// <summary>Subscribes <paramref name="handler"/> to the events named <paramref name="name"/> fired by the
		/// controller on <paramref name="go"/>. Returns the EventSystem handle for <see cref="Unsubscribe"/>.</summary>
		public static int Subscribe(GameObject go, string name, Action<Kanim2FrameEvent> handler)
		{
			if (go == null || name == null || handler == null)
			{
				throw new ArgumentNullException(go == null ? nameof(go) : name == null ? nameof(name) : nameof(handler));
			}
			int hash = new HashedString(name).HashValue;
			return go.Subscribe(FrameEvent, (ctx, data) =>
			{
				if (data is Kanim2FrameEvent ev && ev.NameHash == hash)
				{
					handler(ev);
				}
			}, null);
		}

		/// <summary>Removes a subscription made by <see cref="Subscribe"/>.</summary>
		public static void Unsubscribe(GameObject go, int handle)
		{
			if (go == null)
			{
				return;
			}
			KObject obj = KObjectManager.Instance.Get(go);
			if (obj != null && obj.GetEventSystem(out EventSystem es))
			{
				es.Unsubscribe(handle);
			}
		}

		/// <summary>Called by the loader for each drive: sim anim (beside AnimDrive.AddAnim); replaces that anim's
		/// events on a reload.</summary>
		internal static void AddAnim(string fileName, Kanim2Anim anim)
		{
			if (!byFile.TryGetValue(fileName, out Dictionary<int, Kanim2FrameEvent[]> anims))
			{
				anims = new Dictionary<int, Kanim2FrameEvent[]>();
				byFile[fileName] = anims;
			}
			int key = new HashedString(anim.Name).HashValue;
			if (anims.TryGetValue(key, out Kanim2FrameEvent[] old))
			{
				Declared -= old.Length;
			}
			if (anim.Events.Count == 0)
			{
				anims.Remove(key);
				return;
			}
			var evs = new Kanim2FrameEvent[anim.Events.Count];
			for (int i = 0; i < evs.Length; i++)
			{
				evs[i] = new Kanim2FrameEvent(fileName, anim.Name, anim.Events[i]);
			}
			anims[key] = evs;
			Declared += evs.Length;
		}

		/// <summary>The events of <paramref name="anim"/>, or an empty array.</summary>
		internal static Kanim2FrameEvent[] For(KAnim.Anim anim)
		{
			KAnimFileData data = anim.animFile;
			if (data == null || !byFile.TryGetValue(data.name ?? "", out Dictionary<int, Kanim2FrameEvent[]> anims))
			{
				return None;
			}
			return anims.TryGetValue(anim.hash.HashValue, out Kanim2FrameEvent[] evs) ? evs : None;
		}

		/// <summary>Fires the events of <paramref name="evs"/> crossed between frames <paramref name="prev"/> and
		/// <paramref name="cur"/> (AnimEvent.Play's rule) on <paramref name="go"/>, in declared order.</summary>
		internal static void Fire(GameObject go, Kanim2FrameEvent[] evs, int prev, int cur, long step)
		{
			if (prev == cur)
			{
				return;
			}
			for (int i = 0; i < evs.Length; i++)
			{
				int f = evs[i].Frame;
				bool hit = prev < cur ? prev < f && cur >= f : prev < f || f <= cur;
				if (!hit)
				{
					continue;
				}
				if (step != stepSeen)
				{
					stepSeen = step;
					firedThisStep = 0;
				}
				Fired++;
				firedThisStep++;
				if (firedThisStep > FiredMax)
				{
					FiredMax = firedThisStep;
				}
				go.Trigger(FrameEvent, evs[i]);
			}
		}

		/// <summary>One line with every counter, for logs and canaries.</summary>
		public static string Summary()
		{
			return "kanim2events(declared=" + Declared + " fired=" + Fired + " firedMax=" + FiredMax + ")";
		}
	}
}
