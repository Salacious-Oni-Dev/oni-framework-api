using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace OniFramework.Kanim2
{
	/// <summary>
	/// Named parameters of kanim2 files. A kanim2 file declares <c>params:</c> and <c>bind:</c>
	/// (<see cref="Kanim2Param"/>, <see cref="Kanim2Bind"/>); code sets a param on an entity with
	/// <see cref="Set(GameObject, string, float)"/>, and each binding of that param writes its property: a symbol's
	/// tint, scale, visibility or art (swap), or the controller's frame, play speed or anim (with a crossfade).
	///
	/// <para><b>Change-driven.</b> A Set that does not move the stored value returns at once. A Set that
	/// moves it evaluates that param's bindings at once (no per-frame pass), and each output is compared with the last
	/// one written (tint at byte precision, scale, speed and frame position at 1e-4) and written only when it moved.
	/// <see cref="Writes"/> and <see cref="Evaluations"/> count both, so an idle bound entity costs nothing.</para>
	///
	/// <para><b>Own-build slots.</b> Tint, scale and visibility go to the controller's <c>symbolInstanceGpuData</c> at
	/// the index of the symbol in the controller's own build (<c>curBuild.GetSymbol(name).symbolIndexInSourceBuild</c>),
	/// then <c>SetDirty</c> uploads the block. Klei's by-name setters resolve the name through the batch group, which on a
	/// shared group can name another file's index; this path never does. Visibility also keeps Klei's
	/// hidden set in step, so a later UpdateAllHiddenSymbols agrees.</para>
	///
	/// <para><b>Attach.</b> One PatchTable postfix on <c>KBatchedAnimController.LoadAnims</c> (called
	/// from OnAwake and SwapAnims, so a hot reload re-attaches): when AnimFiles[0] is a kanim2 file with
	/// bindings, the controller gets an internal component that holds the values, seeded with the defaults. Slot
	/// properties (tint, scale, visible, swap) apply the defaults at once (only where they differ from Klei's slot
	/// defaults: visible, scale 1, white); playback properties (frame, speed, anim) act from the first Set that moves
	/// their param, so a state machine's own first Play is not overridden. Nothing is saved: code sets its params again on
	/// load (as MeterController does), and the game-state sources refill on the first tick. The patch goes in only once a file
	/// with bindings is loaded.</para>
	///
	/// <para><b>Game-state sources</b> (<see cref="Kanim2Bindings.Sources"/>) are filled every 200 ms of game time (not while
	/// paused) through the same Set path: cell.temperature / pressure / mass = the mean over a building's placement
	/// cells (the origin cell otherwise), cell.element = the element id at the origin cell (an id the param does not list
	/// leaves the value), storage.colour = the first stored item's substance colour, power = Operational.IsActive (0 or
	/// 1), light = Grid.LightIntensity at the origin cell, time = the cycle percent (0..1).</para>
	/// </summary>
	public static class Kanim2Params
	{
		/// <summary>The SymbolOverrideController priority of a swap binding.</summary>
		internal const int SwapPriority = 7;

		/// <summary>Slot and controller writes made (each symbol slot written counts once).</summary>
		public static long Writes { get; private set; }

		/// <summary>Bindings evaluated (one per binding of a param whose value moved, plus the defaults at attach).</summary>
		public static long Evaluations { get; private set; }

		/// <summary>Offset / rotation / stretch values that changed (a slot offset pair or a side
		/// texture texel half; Kanim2Xform).</summary>
		public static long XformWrites => Kanim2Xform.XformWrites;

		/// <summary>Side texture uploads (Texture2D.Apply) made.</summary>
		public static long XformApplies => Kanim2Xform.Applies;

		/// <summary>Batch materials drawn with the kanim2 shader variant.</summary>
		public static int XformMaterials => Kanim2Xform.MaterialSwaps;

		/// <summary>Light2D outputs written (lux, colour, range, offset, enabled; creation counts one).</summary>
		public static long LightWrites { get; internal set; }

		/// <summary>Light grid rewrites caused (FullRefresh, enable, disable, the first spawn).</summary>
		public static long LightRefreshes { get; internal set; }

		/// <summary>Effects spawned by fx bindings.</summary>
		public static long FxSpawns { get; internal set; }

		/// <summary>Effects of fx bindings alive now.</summary>
		public static int FxLive { get; internal set; }

		/// <summary>FMOD parameters written by sound bindings.</summary>
		public static long SoundWrites { get; internal set; }

		/// <summary>Readout slots written by digits bindings (a glyph or a hide).</summary>
		public static long DigitWrites { get; internal set; }

		/// <summary>Controllers with bindings now.</summary>
		public static int BoundCount => bound.Count;

		/// <summary>Files with bindings the loader registered (by KAnimFile name).</summary>
		public static int BoundFiles => byFileName.Count;

		/// <summary>Crossfades running now.</summary>
		public static int FadesRunning => fades.Count;

		/// <summary>Crossfades started since the process started.</summary>
		public static long FadesStarted => Kanim2Fade.Started;

		/// <summary>Game-state source ticks run since the patch went in.</summary>
		public static long SourceTicks { get; private set; }

		/// <summary>Sets <paramref name="name"/> on <paramref name="go"/>'s bound controller to a number (a float param,
		/// or an enum by index). False when the entity has no bindings or the file has no such param; true otherwise,
		/// whether or not the value moved.</summary>
		public static bool Set(GameObject go, string name, float value)
		{
			Kanim2Bound b = Find(go);
			return b != null && b.Set(name, value);
		}

		/// <summary>Sets an enum param to one of its values. False also for a value the param does not list.</summary>
		public static bool Set(GameObject go, string name, string enumValue)
		{
			Kanim2Bound b = Find(go);
			return b != null && b.SetName(name, enumValue);
		}

		/// <summary>Sets a colour param (the target of <c>tint: param</c>).</summary>
		public static bool Set(GameObject go, string name, Color colour)
		{
			Kanim2Bound b = Find(go);
			return b != null && b.SetColour(name, colour);
		}

		/// <summary>The value of a param (an enum's index; a colour param's red), or NaN when the entity has no bindings
		/// or no such param.</summary>
		public static float Get(GameObject go, string name)
		{
			Kanim2Bound b = Find(go);
			return b == null ? float.NaN : b.Get(name);
		}

		/// <summary>True when <paramref name="go"/>'s controller has bindings now.</summary>
		public static bool IsBound(GameObject go)
		{
			return Find(go) != null;
		}

		/// <summary>One line with every counter, for logs and canaries.</summary>
		public static string Summary()
		{
			return "kanim2params(files=" + byFileName.Count + " installed=" + (installed ? "yes" : "no") + " bound=" + bound.Count +
				" sourced=" + sourced.Count + " writes=" + Writes + " evals=" + Evaluations + " fades=" + fades.Count +
				" ticks=" + SourceTicks + " light=" + LightWrites + "/" + LightRefreshes + " fx=" + FxSpawns + "/" + FxLive +
				" sound=" + SoundWrites + " digits=" + DigitWrites + ")";
		}

		// ------------------------------------------------------------------ registry

		internal sealed class FileBinds
		{
			public Kanim2File Doc;
			public readonly Dictionary<string, int> ParamIndex = new Dictionary<string, int>(StringComparer.Ordinal);
			/// <summary>Per param, the indices into Doc.Binds of its bindings.</summary>
			public List<int>[] ByParam;
			public bool HasSources;
		}

		private static readonly Dictionary<string, FileBinds> byFileName = new Dictionary<string, FileBinds>(StringComparer.Ordinal);
		private static readonly Dictionary<KAnimFileData, FileBinds> byData = new Dictionary<KAnimFileData, FileBinds>();
		internal static readonly HashSet<Kanim2Bound> bound = new HashSet<Kanim2Bound>();
		internal static readonly HashSet<Kanim2Bound> sourced = new HashSet<Kanim2Bound>();
		internal static readonly List<Kanim2Fade> fades = new List<Kanim2Fade>();
		internal static readonly HashSet<Kanim2Bound> tracked = new HashSet<Kanim2Bound>();
		internal static readonly HashSet<Kanim2Bound> pendingG3 = new HashSet<Kanim2Bound>();
		private static readonly List<Kanim2Bound> g3List = new List<Kanim2Bound>();
		private static bool installed;
		private static GameObject host;

		internal static AccessTools.FieldRef<KAnimControllerBase, HashSet<KAnimHashedString>> hiddenSet;
		internal static AccessTools.FieldRef<KAnimControllerBase, float> playSpeed;
		internal static AccessTools.FieldRef<KAnimControllerBase, float> elapsed;

		/// <summary>Called by <see cref="Kanim2Loader"/> for each kanim2 file it registers (boot and hot reload). A file
		/// with no bindings is dropped from the table (a reload that removed them).</summary>
		internal static void AddFile(string fileName, Kanim2File doc)
		{
			byData.Clear();
			if (doc == null || doc.Binds.Count == 0 || doc.Params.Count == 0)
			{
				byFileName.Remove(fileName);
				return;
			}
			var fb = new FileBinds { Doc = doc, ByParam = new List<int>[doc.Params.Count] };
			for (int i = 0; i < doc.Params.Count; i++)
			{
				fb.ParamIndex[doc.Params[i].Name] = i;
				fb.ByParam[i] = new List<int>();
				if (doc.Params[i].Source != null)
				{
					fb.HasSources = true;
				}
			}
			for (int i = 0; i < doc.Binds.Count; i++)
			{
				if (doc.Binds[i].Param != null && fb.ParamIndex.TryGetValue(doc.Binds[i].Param, out int p))
				{
					fb.ByParam[p].Add(i);
				}
			}
			byFileName[fileName] = fb;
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
				hiddenSet = AccessTools.FieldRefAccess<KAnimControllerBase, HashSet<KAnimHashedString>>("hiddenSymbolsSet");
				playSpeed = AccessTools.FieldRefAccess<KAnimControllerBase, float>("playSpeed");
				elapsed = AccessTools.FieldRefAccess<KAnimControllerBase, float>("elapsedTime");
			}
			catch (Exception e)
			{
				FrameworkLog.Error("KANIM2-ERROR Kanim2Params: a KAnimControllerBase member does not resolve (" + e.Message +
					"); bindings are off");
				return;
			}
			if (!PatchTable.Declare(PatchTable.OwnerOf(typeof(Kanim2Params).Assembly), typeof(KBatchedAnimController),
				nameof(KBatchedAnimController.LoadAnims), null, PatchKind.Postfix, typeof(Kanim2Params), nameof(LoadAnimsPostfix),
				PatchFlags.Lazy))
			{
				FrameworkLog.Error("KANIM2-ERROR Kanim2Params: the LoadAnims patch did not apply (patch table MISSING above); " +
					"bindings are off");
			}
		}

		private static FileBinds Of(KAnimFile file)
		{
			KAnimFileData data = file == null ? null : file.GetData();
			if (data == null)
			{
				return null;
			}
			if (!byData.TryGetValue(data, out FileBinds fb))
			{
				byFileName.TryGetValue(data.name ?? "", out fb);
				byData[data] = fb;
			}
			return fb;
		}

		private static Kanim2Bound Find(GameObject go)
		{
			if (go == null)
			{
				return null;
			}
			Kanim2Bound b = go.GetComponent<Kanim2Bound>();
			return b != null && b.Files != null ? b : null;
		}

		// Not attributed: lazy PatchTable record, applied once a file with bindings is loaded.
		private static void LoadAnimsPostfix(KBatchedAnimController __instance)
		{
			try
			{
				KAnimFile[] files = __instance.AnimFiles;
				FileBinds fb = files != null && files.Length > 0 ? Of(files[0]) : null;
				Kanim2Bound b = __instance.GetComponent<Kanim2Bound>();
				if (fb == null)
				{
					b?.Detach();
					return;
				}
				if (b == null)
				{
					b = __instance.gameObject.AddComponent<Kanim2Bound>();
				}
				b.Attach(__instance, fb);
				EnsureHost();
			}
			catch (Exception e)
			{
				FrameworkLog.Error("KANIM2-ERROR Kanim2Params attach " + __instance.name + ": " + e.Message);
			}
		}

		internal static void EnsureHost()
		{
			if (host != null)
			{
				return;
			}
			host = new GameObject("Kanim2Params");
			UnityEngine.Object.DontDestroyOnLoad(host);
			host.AddComponent<Kanim2ParamsHost>();
		}

		internal static void CountWrite(int n = 1)
		{
			Writes += n;
		}

		internal static void CountEval()
		{
			Evaluations++;
		}

		// ------------------------------------------------------------------ host: fades every frame, game-state sources every 200 ms

		private static float sourceClock;
		private static readonly List<Kanim2Bound> tickList = new List<Kanim2Bound>();

		internal static void HostUpdate()
		{
			for (int i = fades.Count - 1; i >= 0; i--)
			{
				if (!fades[i].Step(Time.unscaledDeltaTime))
				{
					fades.RemoveAt(i);
				}
			}
			if (pendingG3.Count > 0)
			{
				g3List.Clear();
				g3List.AddRange(pendingG3);
				foreach (Kanim2Bound b in g3List)
				{
					if (b == null || b.FlushG3())
					{
						pendingG3.Remove(b);
					}
				}
			}
			if (tracked.Count > 0)
			{
				g3List.Clear();
				g3List.AddRange(tracked);
				foreach (Kanim2Bound b in g3List)
				{
					if (b == null)
					{
						tracked.Remove(b);
					}
					else
					{
						b.TrackTick();
					}
				}
			}
			if (sourced.Count == 0 || Game.Instance == null)
			{
				return;
			}
			sourceClock += Time.deltaTime;
			if (sourceClock < 0.2f)
			{
				return;
			}
			sourceClock = 0f;
			SourceTicks++;
			tickList.Clear();
			tickList.AddRange(sourced);
			foreach (Kanim2Bound b in tickList)
			{
				if (b != null)
				{
					b.FillSources();
				}
			}
		}
	}

	internal sealed class Kanim2ParamsHost : MonoBehaviour
	{
		private void Update()
		{
			try
			{
				Kanim2Params.HostUpdate();
			}
			catch (Exception e)
			{
				FrameworkLog.Error("KANIM2-ERROR Kanim2Params update: " + e.Message);
			}
		}
	}

	/// <summary>The values and last-written outputs of one bound controller.</summary>
	internal sealed partial class Kanim2Bound : MonoBehaviour
	{
		internal Kanim2Params.FileBinds Files;
		private KBatchedAnimController kbac;
		private KAnim.Build build;
		private float[] values;
		private Color[] colours;
		// Per binding: the own-build symbol indices and hashes of its symbols (-1 = not in this build), and the last
		// output written (NaN = none yet).
		private int[][] symIdx;
		private KAnimHashedString[][] symHash;
		private float[][] last;
		private string[] lastName;
		private SymbolInstanceGpuData gpuSeen;
		private readonly float[] scratch = new float[4];

		internal void Attach(KBatchedAnimController k, Kanim2Params.FileBinds fb)
		{
			float[] oldValues = values;
			Color[] oldColours = colours;
			Kanim2Params.FileBinds oldFiles = Files;
			// A LoadAnims that kept the batch group keeps the slot block: same file, nothing to do; another file, the
			// last outputs are unknown (NaN), so every slot binding writes once.
			bool sameGpu = gpuSeen != null && ReferenceEquals(k.symbolInstanceGpuData, gpuSeen);
			if (sameGpu && ReferenceEquals(oldFiles, fb) && ReferenceEquals(k.curBuild, build))
			{
				return;
			}
			if (Files != null)
			{
				DropG3();
			}
			gpuSeen = k.symbolInstanceGpuData;
			kbac = k;
			Files = fb;
			build = k.curBuild;
			Kanim2File doc = fb.Doc;
			values = new float[doc.Params.Count];
			colours = new Color[doc.Params.Count];
			for (int i = 0; i < doc.Params.Count; i++)
			{
				values[i] = doc.Params[i].Initial;
				colours[i] = Color.white;
				// A re-attach (SwapAnims, hot reload) keeps the values set so far, by name.
				if (oldFiles != null && oldFiles.ParamIndex.TryGetValue(doc.Params[i].Name, out int o) && oldValues != null && o < oldValues.Length)
				{
					values[i] = oldValues[o];
					colours[i] = oldColours[o];
				}
			}
			int n = doc.Binds.Count;
			symIdx = new int[n][];
			symHash = new KAnimHashedString[n][];
			last = new float[n][];
			lastName = new string[n];
			for (int i = 0; i < n; i++)
			{
				Kanim2Bind bd = doc.Binds[i];
				symIdx[i] = new int[bd.Symbols.Count];
				symHash[i] = new KAnimHashedString[bd.Symbols.Count];
				for (int s = 0; s < bd.Symbols.Count; s++)
				{
					symHash[i][s] = new KAnimHashedString(bd.Symbols[s]);
					KAnim.Build.Symbol sym = build?.GetSymbol(symHash[i][s]);
					symIdx[i][s] = sym == null ? -1 : sym.symbolIndexInSourceBuild;
				}
				// The slot is new (LoadAnims made fresh symbolInstanceGpuData when the group was set), so the last
				// output is Klei's default: visible, scale 1, white. Playback has none yet.
				switch (sameGpu ? "" : bd.Property)
				{
					case "tint": last[i] = new[] { 1f, 1f, 1f, 1f }; break;
					case "scale": last[i] = new[] { 1f }; break;
					case "visible": last[i] = new[] { 1f }; break;
					case "offset": last[i] = new[] { 0f, 0f }; break;
					case "rotation": last[i] = new[] { 0f }; break;
					case "stretch": last[i] = new[] { 1f, 1f }; break;
					default:
						last[i] = bd.Property == "tint" || bd.Property == "light_colour" ? new[] { float.NaN, float.NaN, float.NaN, float.NaN }
							: bd.Property == "offset" || bd.Property == "stretch" ? new[] { float.NaN, float.NaN } : new[] { float.NaN };
						break;
				}
			}
			SetupG3();
			Kanim2Params.bound.Add(this);
			if (fb.HasSources)
			{
				Kanim2Params.sourced.Add(this);
			}
			else
			{
				Kanim2Params.sourced.Remove(this);
			}
			bool written = false;
			for (int i = 0; i < n; i++)
			{
				string prop = doc.Binds[i].Property;
				if (Kanim2Bindings.IsSymbolProperty(prop) || IsG3Object(prop))
				{
					written |= Apply(i);
				}
				else if (oldFiles != null)
				{
					written |= Apply(i);
				}
			}
			if (written)
			{
				kbac.SetDirty();
			}
			FlushLights();
		}

		/// <summary>A crossfade child (same file) takes the parent's values; only the slot properties are applied, so
		/// the outgoing anim looks as the parent did and plays nothing of its own.</summary>
		internal void CopySlotsFrom(Kanim2Bound parent)
		{
			if (Files == null || parent == null || !ReferenceEquals(parent.Files, Files))
			{
				return;
			}
			Kanim2Params.sourced.Remove(this);
			fadeChild = true;
			DropG3();
			Array.Copy(parent.values, values, values.Length);
			Array.Copy(parent.colours, colours, colours.Length);
			bool written = false;
			for (int i = 0; i < Files.Doc.Binds.Count; i++)
			{
				string prop = Files.Doc.Binds[i].Property;
				if (Kanim2Bindings.IsSymbolProperty(prop) && !IsG3Object(prop))
				{
					written |= Apply(i);
				}
			}
			if (written)
			{
				kbac.SetDirty();
			}
		}

		internal void Detach()
		{
			DropG3();
			Files = null;
			Kanim2Params.bound.Remove(this);
			Kanim2Params.sourced.Remove(this);
		}

		private void OnDestroy()
		{
			Detach();
		}

		private int Index(string name)
		{
			return Files != null && name != null && Files.ParamIndex.TryGetValue(name, out int i) ? i : -1;
		}

		internal float Get(string name)
		{
			int p = Index(name);
			if (p < 0)
			{
				return float.NaN;
			}
			return Files.Doc.Params[p].IsColour ? colours[p].r : values[p];
		}

		internal bool Set(string name, float value)
		{
			int p = Index(name);
			if (p < 0 || Files.Doc.Params[p].IsColour || float.IsNaN(value))
			{
				return false;
			}
			if (values[p] == value)
			{
				return true;
			}
			values[p] = value;
			Changed(p);
			return true;
		}

		internal bool SetName(string name, string enumValue)
		{
			int p = Index(name);
			if (p < 0)
			{
				return false;
			}
			int i = Files.Doc.Params[p].Values.IndexOf(enumValue);
			return i >= 0 && Set(name, i);
		}

		internal bool SetColour(string name, Color colour)
		{
			int p = Index(name);
			if (p < 0 || !Files.Doc.Params[p].IsColour)
			{
				return false;
			}
			if (colours[p] == colour)
			{
				return true;
			}
			colours[p] = colour;
			Changed(p);
			return true;
		}

		private void Changed(int p)
		{
			if (kbac == null)
			{
				return;
			}
			bool written = false;
			foreach (int i in Files.ByParam[p])
			{
				written |= Apply(i);
			}
			if (written)
			{
				kbac.SetDirty();
			}
			FlushLights();
		}

		private static bool Near(float a, float b, float eps)
		{
			return !float.IsNaN(a) && Math.Abs(a - b) <= eps;
		}

		private static byte Byte(float c)
		{
			return (byte)Mathf.Clamp(Mathf.RoundToInt(c * 255f), 0, 255);
		}

		// Evaluates binding i and writes what moved. True when a slot was written (the caller marks the batch dirty).
		private bool Apply(int i)
		{
			Kanim2File doc = Files.Doc;
			Kanim2Bind bd = doc.Binds[i];
			if (bd.Param == null || !Files.ParamIndex.TryGetValue(bd.Param, out int p))
			{
				return false;
			}
			Kanim2Param prm = doc.Params[p];
			float v = values[p];
			float[] l = last[i];
			Kanim2Params.CountEval();
			SymbolInstanceGpuData gpu = kbac.symbolInstanceGpuData;
			switch (bd.Property)
			{
				case "tint":
				{
					if (bd.TintFromParam)
					{
						Color c0 = colours[p];
						scratch[0] = c0.r; scratch[1] = c0.g; scratch[2] = c0.b; scratch[3] = c0.a;
					}
					else if (bd.Ramp != null && bd.Ramp.Count > 0)
					{
						Kanim2Bindings.Eval(bd.Ramp, bd.Step, v, scratch);
					}
					else
					{
						return false;
					}
					bool same = true;
					for (int k = 0; k < 4; k++)
					{
						if (float.IsNaN(l[k]) || Byte(l[k]) != Byte(scratch[k]))
						{
							same = false;
						}
					}
					if (same || gpu == null)
					{
						return false;
					}
					var c = new Color(Byte(scratch[0]) / 255f, Byte(scratch[1]) / 255f, Byte(scratch[2]) / 255f, Byte(scratch[3]) / 255f);
					for (int k = 0; k < 4; k++)
					{
						l[k] = scratch[k];
					}
					return Slots(i, s => gpu.SetSymbolTint(s, c));
				}
				case "scale":
				{
					if (bd.Ramp == null || bd.Ramp.Count == 0)
					{
						return false;
					}
					float sc = Kanim2Bindings.Eval1(bd.Ramp, bd.Step, v);
					if (Near(l[0], sc, 1e-4f) || gpu == null)
					{
						return false;
					}
					l[0] = sc;
					return Slots(i, s => gpu.SetSymbolScale(s, sc));
				}
				case "offset":
				case "stretch":
				{
					if (bd.Ramp == null || bd.Ramp.Count == 0 || gpu == null)
					{
						return false;
					}
					var xy = new float[2];
					Kanim2Bindings.Eval(bd.Ramp, bd.Step, v, xy);
					if (Near(l[0], xy[0], 1e-4f) && Near(l[1], xy[1], 1e-4f))
					{
						return false;
					}
					l[0] = xy[0];
					l[1] = xy[1];
					return bd.Property == "offset"
						? Slots(i, s => Kanim2Xform.SetOffset(gpu, s, xy[0], xy[1]))
						: Slots(i, s => Kanim2Xform.SetStretch(gpu, s, xy[0], xy[1]));
				}
				case "rotation":
				{
					if (bd.Ramp == null || bd.Ramp.Count == 0 || gpu == null)
					{
						return false;
					}
					float deg = Kanim2Bindings.Eval1(bd.Ramp, bd.Step, v);
					if (Near(l[0], deg, 1e-4f))
					{
						return false;
					}
					l[0] = deg;
					return Slots(i, s => Kanim2Xform.SetRotation(gpu, s, deg));
				}
				case "visible":
				{
					bool show = Kanim2Bindings.Visible(bd, prm, v);
					float f = show ? 1f : 0f;
					if (l[0] == f || gpu == null)
					{
						return false;
					}
					l[0] = f;
					HashSet<KAnimHashedString> hidden = Kanim2Params.hiddenSet(kbac);
					foreach (KAnimHashedString h in symHash[i])
					{
						if (show)
						{
							hidden.Remove(h);
						}
						else
						{
							hidden.Add(h);
						}
					}
					return Slots(i, s => gpu.SetVisible(s, show));
				}
				case "swap":
				{
					string src = Kanim2Bindings.Mapped(bd, prm, v);
					if (src == lastName[i])
					{
						return false;
					}
					SymbolOverrideController soc = kbac.GetComponent<SymbolOverrideController>();
					if (soc == null && src == null)
					{
						lastName[i] = null;
						return false;
					}
					if (soc == null)
					{
						soc = kbac.SetupSymbolOverriding();
					}
					KAnim.Build.Symbol source = src == null ? null : build?.GetSymbol(new KAnimHashedString(src));
					lastName[i] = src;
					foreach (string target in bd.Symbols)
					{
						if (source != null)
						{
							soc.AddSymbolOverride(new HashedString(target), source, Kanim2Params.SwapPriority);
						}
						else
						{
							soc.RemoveSymbolOverride(new HashedString(target), Kanim2Params.SwapPriority);
						}
						Kanim2Params.CountWrite();
					}
					return false;
				}
				case "frame":
				{
					float t = Kanim2Bindings.FramePosition(bd, prm, v);
					bool onAnim = kbac.CurrentAnim != null && kbac.CurrentAnim.name == bd.FrameAnim;
					if (onAnim && Near(l[0], t, 1e-4f))
					{
						return false;
					}
					if (!onAnim)
					{
						kbac.Play(bd.FrameAnim, KAnim.PlayMode.Paused);
						Kanim2Params.CountWrite();
					}
					l[0] = t;
					kbac.SetPositionPercent(t);
					Kanim2Params.CountWrite();
					return false;
				}
				case "speed":
				{
					if (bd.Ramp == null || bd.Ramp.Count == 0)
					{
						return false;
					}
					float m = Kanim2Bindings.Eval1(bd.Ramp, bd.Step, v);
					if (Near(l[0], m, 1e-4f))
					{
						return false;
					}
					// PlaySpeedMultiplier is read only when an anim starts (KAnimControllerBase), so the running
					// anim's playSpeed (= speed x multiplier) moves with it.
					float old = kbac.PlaySpeedMultiplier;
					float baseSpeed = old > 0f ? Kanim2Params.playSpeed(kbac) / old : 1f;
					kbac.PlaySpeedMultiplier = m;
					Kanim2Params.playSpeed(kbac) = baseSpeed * m;
					l[0] = m;
					Kanim2Params.CountWrite();
					return false;
				}
				case "lux":
				case "light_colour":
				case "light_range":
					ApplyLight(i, bd, v);
					return false;
				case "fx":
					ApplyFx(i, bd, prm, v);
					return false;
				case "sound":
					ApplySound(i, bd, v);
					return false;
				case "digits":
					return ApplyDigits(i, bd, v);
				case "anim":
				{
					string anim = Kanim2Bindings.Mapped(bd, prm, v);
					if (anim == null || (kbac.CurrentAnim != null && kbac.CurrentAnim.name == anim))
					{
						return false;
					}
					if ((bd.Fade ?? 0f) > 0f && kbac.CurrentAnim != null && !(bd.Queue ?? false))
					{
						Kanim2Fade.Start(kbac, bd.Fade.Value);
					}
					if (bd.Queue ?? false)
					{
						kbac.Queue(anim, KAnim.PlayMode.Loop);
					}
					else
					{
						kbac.Play(anim, KAnim.PlayMode.Loop);
					}
					Kanim2Params.CountWrite();
					return false;
				}
			}
			return false;
		}

		private bool Slots(int i, Action<int> write)
		{
			bool any = false;
			foreach (int s in symIdx[i])
			{
				if (s >= 0)
				{
					write(s);
					Kanim2Params.CountWrite();
					any = true;
				}
			}
			return any;
		}

		// Game-state sources: the sim values this file's params name, through the Set path.
		internal void FillSources()
		{
			if (Files == null || kbac == null)
			{
				return;
			}
			int origin = Grid.PosToCell(kbac.transform.GetPosition());
			if (!Grid.IsValidCell(origin))
			{
				return;
			}
			Building building = kbac.GetComponent<Building>();
			int[] cells = building != null ? building.PlacementCells : null;
			Kanim2File doc = Files.Doc;
			for (int p = 0; p < doc.Params.Count; p++)
			{
				Kanim2Param prm = doc.Params[p];
				switch (prm.Source)
				{
					case null:
						break;
					case "cell.temperature":
						Set(prm.Name, Mean(cells, origin, c => Grid.Temperature[c]));
						break;
					case "cell.pressure":
						Set(prm.Name, Mean(cells, origin, c => Grid.Pressure[c]));
						break;
					case "cell.mass":
						Set(prm.Name, Mean(cells, origin, c => Grid.Mass[c]));
						break;
					case Kanim2Bindings.CellElement:
						Element e = Grid.Element[origin];
						if (e != null)
						{
							SetName(prm.Name, e.id.ToString());
						}
						break;
					case Kanim2Bindings.StorageColour:
						Storage st = kbac.GetComponent<Storage>();
						PrimaryElement pe = st != null && st.Count > 0 && st.items[0] != null ? st.items[0].GetComponent<PrimaryElement>() : null;
						if (pe != null && pe.Element != null && pe.Element.substance != null)
						{
							SetColour(prm.Name, pe.Element.substance.colour);
						}
						break;
					case "power":
						Operational op = kbac.GetComponent<Operational>();
						Set(prm.Name, op != null && op.IsActive ? 1f : 0f);
						break;
					case "light":
						Set(prm.Name, Grid.LightIntensity[origin]);
						break;
					case "time":
						if (GameClock.Instance != null)
						{
							Set(prm.Name, GameClock.Instance.GetCurrentCycleAsPercentage());
						}
						break;
				}
			}
		}

		private static float Mean(int[] cells, int origin, Func<int, float> read)
		{
			if (cells == null || cells.Length == 0)
			{
				return read(origin);
			}
			double sum = 0;
			int n = 0;
			foreach (int c in cells)
			{
				if (Grid.IsValidCell(c))
				{
					sum += read(c);
					n++;
				}
			}
			return n == 0 ? read(origin) : (float)(sum / n);
		}
	}

	/// <summary>
	/// One crossfade: a transient controller on the MeterController prefab (the child-controller shape Klei's
	/// MeterController uses), holding the outgoing anim at its current time just in front of the entity, its
	/// TintColour alpha going 1 -&gt; 0 over the fade (the batched-animation shader's alpha = texel
	/// alpha x vertex colour), then destroyed. One write per frame, only while it runs.
	/// </summary>
	internal sealed class Kanim2Fade
	{
		private KBatchedAnimController child;
		private float time, length;
		private Color32 tint;

		/// <summary>The fade children made since the process started (canary).</summary>
		internal static long Started;

		internal static void Start(KBatchedAnimController from, float seconds)
		{
			GameObject prefab = Assets.GetPrefab(MeterConfig.ID);
			if (prefab == null || from.CurrentAnim == null)
			{
				return;
			}
			GameObject go = UnityEngine.Object.Instantiate(prefab);
			go.name = from.name + ".kanim2fade";
			go.SetActive(false);
			go.transform.parent = from.transform;
			Vector3 pos = from.transform.GetPosition();
			pos.z -= 0.01f;
			go.transform.SetPosition(pos);
			KBatchedAnimTracker tracker = go.GetComponent<KBatchedAnimTracker>();
			if (tracker != null)
			{
				UnityEngine.Object.Destroy(tracker);
			}
			KBatchedAnimController k = go.GetComponent<KBatchedAnimController>();
			k.AnimFiles = new KAnimFile[] { from.AnimFiles[0] };
			k.initialAnim = from.CurrentAnim.name;
			k.initialMode = KAnim.PlayMode.Paused;
			k.fgLayer = Grid.SceneLayer.NoLayer;
			k.isMovable = true;
			k.FlipX = from.FlipX;
			k.FlipY = from.FlipY;
			k.sceneLayer = from.sceneLayer;
			go.SetActive(true);
			// Activation ran the child's LoadAnims, so it is bound to the same file: it takes the parent's slot values.
			go.GetComponent<Kanim2Bound>()?.CopySlotsFrom(from.GetComponent<Kanim2Bound>());
			k.SetElapsedTime(Kanim2Params.elapsed(from));
			k.TintColour = from.TintColour;
			var f = new Kanim2Fade { child = k, length = seconds, tint = from.TintColour };
			Kanim2Params.fades.Add(f);
			Started++;
		}

		/// <summary>Advances the fade; false once it is over (the child is gone).</summary>
		internal bool Step(float dt)
		{
			if (child == null)
			{
				return false;
			}
			time += dt;
			if (time >= length)
			{
				UnityEngine.Object.Destroy(child.gameObject);
				child = null;
				return false;
			}
			Color32 c = tint;
			c.a = (byte)Mathf.Clamp(Mathf.RoundToInt(tint.a * (1f - time / length)), 0, 255);
			child.TintColour = c;
			Kanim2Params.CountWrite();
			return true;
		}
	}
}
