using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using KMod;
using UnityEngine;
using UnityEngine.Rendering;

namespace OniFramework.Kanim2
{
	/// <summary>
	/// Loads kanim2 text files into the game as ordinary mod kanims. Off by default: nothing is patched and nothing is
	/// scanned until a mod sets <see cref="Enabled"/> or calls <see cref="AddFolder"/> from its <c>OnLoad</c>.
	///
	/// <para><b>Declaration.</b> Every enabled mod's <c>kanim2/</c> folder is scanned, recursively, for
	/// <c>*.kanim2.yaml</c>, <c>*.kanim2.yml</c> and <c>*.kanim2.json</c>, in the game's mod order, with the game's own
	/// filter (<c>Mod.IsEnabledForActiveDlc</c>, as <c>KMod.Manager</c> applies it). <see cref="AddFolder"/> adds another
	/// folder of a mod. A file's kanim is named <c>&lt;name&gt;_kanim</c>, as a classic
	/// <c>anim/&lt;group&gt;/&lt;name&gt;/</c> folder is (<c>KMod.Mod</c>).</para>
	///
	/// <para><b>Output.</b> Each file is parsed, validated and compiled by the Library to the classic
	/// build and anim bytes, its <c>pages:</c> PNGs are loaded the way the game loads a classic mod's PNGs
	/// (<c>new Texture2D(2, 2)</c> + <c>ImageConversion.LoadImage</c>, as <c>KMod.Mod</c> does, bound as ModSprites binds
	/// it; name left empty so <c>KAnimBatch</c>'s streamed-texture swap never matches it), and the triplet goes to
	/// <c>ModUtil.AddKAnimMod</c>, the game's own mod path. An <c>atlas: pack</c> file has its source PNGs
	/// decoded by the same <c>LoadImage</c> and packed by <c>Kanim2Pack</c>; each packed page becomes a
	/// <c>Texture2D(w, h, ARGB32, mipChain: true)</c>, the format and mip chain <c>LoadImage</c> gives an RGBA PNG, and the
	/// packed <c>atlas: keep</c> document is what compiles. One <c>KANIM2-BOOT</c> line gives the boot cost.</para>
	///
	/// <para><b>When.</b> One postfix on <c>KMod.Manager.Load(Content)</c>, on its Animation pass in
	/// <c>Assets</c>: the group file exists there (<c>Assets</c> creates it just before, so <c>AddKAnimMod</c> cannot run
	/// from <c>OnLoad</c>), every classic mod kanim is registered, and the game has not yet copied
	/// <c>ModLoadedKAnims</c> into its table or parsed anything. A per-mod hook on
	/// <c>Mod.LoadAnimation</c> would miss a mod whose only art is <c>kanim2/</c>.</para>
	///
	/// <para><b>Duplicate names.</b> The postfix runs after every classic kanim, so the loader decides each
	/// name itself before it calls the game. A kanim2 whose name is already taken (a stock kanim, a classic mod kanim,
	/// or another mod's kanim2) is skipped, <c>KANIM2-SKIP</c>, unless it says <c>override: true</c>; with it, the later
	/// mod in load order wins, as the game's classic replace in <c>KAnimGroupFile</c> does. A stock name always needs
	/// <c>override: true</c>. A mod that has the same name twice, as kanim2 and classic or as two kanim2 files, is an
	/// error and its kanim2 copy is skipped.</para>
	///
	/// <para><b>Skipped files.</b> A file skipped for an error (it does not parse, validate, load its
	/// pages, pack or compile) leaves a magenta <c>Kanim2Placeholder</c> under its name, <c>KANIM2-PLACEHOLDER</c>, when
	/// nothing else holds the name, because a def that names a missing anim crashes prefab creation
	/// (<c>BuildingTemplates</c> stores the null, <c>KBatchedAnimController</c> reads it).</para>
	///
	/// <para><b>Hot reload.</b> With <see cref="HotReload"/> on, a main-thread watcher re-reads a
	/// kanim2 file (and its pages and images) when it changes and swaps it in as a new generation, the changed file only
	/// (<c>Kanim2LoaderReload</c>).</para>
	///
	/// <para><b>Art-only mods.</b> The game disables a mod with no DLL and no <c>anim/</c> as having no content
	/// (<c>KMod.Mod</c>), so a mod whose only art is <c>kanim2/</c> must ship a DLL or an empty <c>anim/</c>
	/// folder.</para>
	/// </summary>
	public static partial class Kanim2Loader
	{
		private const string Folder = "kanim2";

		private sealed class Queued
		{
			public Mod Mod;
			public string Path;
		}

		private sealed class Candidate
		{
			public Mod Mod;
			public int Order;
			public string File;
			public string Dir;
			public Kanim2File Doc;
			public string Key;
		}

		// A winner placed on a shared page: its keep document, the page texture and the group it joins.
		private sealed class SharedSlot
		{
			public Kanim2Pack.SharedFile File;
			public Texture2D Page;
			public int PageIndex, Group;
		}

		// A file skipped for an error: the name it would have registered and the anim names it declared.
		private sealed class Failed
		{
			public string Key;
			public List<string> Anims;
			public string Tag;
			public bool FromFileName;
			public string File;
			public Kanim2File Doc;
		}

		private static readonly HashSet<string> placeholderNames = new HashSet<string>();

		// Every shared page texture, so the AddTextures prefix touches nothing else.
		private static readonly HashSet<Texture2D> sharedTextures = new HashSet<Texture2D>();
		private static bool texturesPatched;

		private static readonly List<Queued> queued = new List<Queued>();
		private static bool enabled;
		private static bool installed;
		private static bool loaded;

		/// <summary>The number of kanim2 files registered with the game by the last Animation pass.</summary>
		public static int LoadedCount { get; private set; }

		/// <summary>The number of kanim2 files the last Animation pass skipped (errors, DLC filters, name clashes).</summary>
		public static int SkippedCount { get; private set; }

		/// <summary>When true (the default), the atlas: pack winners without
		/// override: true are packed onto shared pages (Kanim2Pack.PackShared) and registered in shared batch groups
		/// <c>kanim2_shared_&lt;k&gt;</c>, so kanim2 entities on one layer and chunk draw in one call instead of one call
		/// per kanim (ModUtil.AddKAnimMod's DontGroup puts every mod kanim in its own group, see AnimCommandFile).
		/// Set it before the Animation pass (OnLoad); false keeps one group per file.</summary>
		public static bool SharePages { get; set; } = true;

		/// <summary>Files registered on a shared page in the last Animation pass.</summary>
		public static int SharedFiles { get; private set; }

		/// <summary>Shared pages made in the last Animation pass.</summary>
		public static int SharedPages { get; private set; }

		/// <summary>Shared batch groups the shared pages went into in the last Animation pass.</summary>
		public static int SharedGroups { get; private set; }

		/// <summary>Builds whose page the AddTextures prefix pointed back at the copy already in their group
		/// (shared files minus shared pages, once the game has parsed every group).</summary>
		public static int SharedReused { get; private set; }

		/// <summary>Magenta stand-ins (Kanim2Placeholder) the last Animation pass
		/// registered under the names of kanim2 files it skipped for errors (a file that does not parse, validate, load
		/// its pages, pack or compile) when nothing else holds the name, so a def that names one gets a drawable anim
		/// instead of the null that crashes prefab creation (BuildingTemplates stores it, KBatchedAnimController reads it).
		/// DLC-filtered files and files that lose a name clash get none: the DLC's defs are off, or the holder stays.</summary>
		public static int PlaceholderCount { get; private set; }

		/// <summary>Packed pages (solo and shared) the last
		/// Animation pass (and hot reloads since) composed on the GPU: Graphics.CopyTexture of every placed frame image and
		/// its padding into a RenderTexture, RenderTexture.GenerateMips, then CopyTexture of every mip into the page
		/// Texture2D. The page's CPU copy is not filled (nothing in the game reads it).</summary>
		public static int GpuPages { get; private set; }

		/// <summary>Packed pages built on the CPU instead (SetPixels32 + Apply): the device has no CopyTexture to and
		/// from render textures, or a source's TextureFormat differs from the page's. <see cref="CpuPageReason"/> names
		/// the first.</summary>
		public static int CpuPages { get; private set; }

		/// <summary>Why the first <see cref="CpuPages"/> page was built on the CPU, or null.</summary>
		public static string CpuPageReason { get; private set; }

		/// <summary>True when the last Animation pass measured
		/// the trim boxes, content hashes and dedupe compares of atlas: pack files on the GPU (compute kernels Kanim2Bounds,
		/// Kanim2Hash, Kanim2Same) and decoded their sources without reading the pixels back. Decided once per pass: the
		/// device has compute, the three kernels load and are supported, and the GPU page path's CopyTexture support is there.
		/// False: the whole pass ran the CPU path, <see cref="GpuMeasureReason"/> says why.</summary>
		public static bool GpuMeasure { get; private set; }

		/// <summary>Why <see cref="GpuMeasure"/> is false, or null.</summary>
		public static string GpuMeasureReason { get; private set; }

		/// <summary>Sources a GPU-measure pass still read back, because LoadImage gave a format other than ARGB32 (an
		/// ARGB32 copy is uploaded as the source texture); <see cref="DecodeReadbackReason"/> names the first format.</summary>
		public static int DecodeReadbacks { get; private set; }

		/// <summary>The format of the first <see cref="DecodeReadbacks"/> source, or null.</summary>
		public static string DecodeReadbackReason { get; private set; }

		/// <summary>Milliseconds the last pass spent in the GPU measure passes (inside its pack time).</summary>
		public static double MeasureMs { get; private set; }

		// The pass's pixel ops: the GPU ones, or null for the CPU path (Kanim2Pack with no ops).
		private static Kanim2Gpu gpu;

		/// <summary>True when <paramref name="kanimName"/> (e.g. <c>mybuilding_kanim</c>) is held by a placeholder from
		/// the last Animation pass.</summary>
		public static bool IsPlaceholder(string kanimName)
		{
			return kanimName != null && placeholderNames.Contains(kanimName);
		}

		/// <summary>The batch group id of shared group <paramref name="group"/>.</summary>
		public static string SharedGroupId(int group)
		{
			return "kanim2_shared_" + group;
		}

		/// <summary>
		/// Turns the loader on for this game process. Set it from a mod's <c>OnLoad</c>; the Animation pass runs after
		/// every <c>OnLoad</c>. Default false: with it false nothing is patched or scanned. Setting it false again
		/// before the Animation pass loads nothing.
		/// </summary>
		public static bool Enabled
		{
			get { return enabled; }
			set
			{
				enabled = value;
				if (value)
				{
					Install();
				}
			}
		}

		/// <summary>
		/// Adds a folder of <paramref name="mod"/>, relative to its content path, to scan for kanim2 files besides its
		/// <c>kanim2/</c> folder. Call it from the mod's <c>OnLoad</c> (pass <c>UserMod2.mod</c>); the folder is read on
		/// the Animation pass, in the mod's place in the load order. It does not turn the loader on.
		/// </summary>
		public static void AddFolder(Mod mod, string relativePath)
		{
			if (mod == null || string.IsNullOrEmpty(relativePath))
			{
				FrameworkLog.Error("KANIM2-ERROR Kanim2Loader.AddFolder needs a mod and a relative path");
				return;
			}
			if (loaded)
			{
				FrameworkLog.Error("KANIM2-ERROR Kanim2Loader.AddFolder(" + mod.title + ", " + relativePath +
					") after the Animation pass; call it from OnLoad");
				return;
			}
			queued.Add(new Queued { Mod = mod, Path = Path.GetFullPath(Path.Combine(mod.ContentPath, relativePath)) });
			Install();
		}

		private static void Install()
		{
			if (installed)
			{
				return;
			}
			installed = true;
			if (!PatchTable.Declare(PatchTable.OwnerOf(typeof(Kanim2Loader).Assembly), typeof(Manager),
				nameof(Manager.Load), null, PatchKind.Postfix, typeof(Kanim2Loader), nameof(ManagerLoadPostfix),
				PatchFlags.Lazy))
			{
				FrameworkLog.Error("KANIM2-ERROR KMod.Manager.Load could not be patched; no kanim2 file will load");
			}
		}

		// Not attributed: a game where no mod turns the loader on patches nothing.
		private static void ManagerLoadPostfix(Manager __instance, Content content)
		{
			if ((content & Content.Animation) == 0 || loaded)
			{
				return;
			}
			// The game loads each mod's animation once per process (Mod.Load's loaded_content guard);
			// so does this.
			loaded = true;
            // Provenance is needed for a later studio adoption even when KANIM2 boot loading is disabled.
            try { CaptureClassicOwners(__instance); }
            catch (Exception ex) { FrameworkLog.Warn("KANIM2 classic provenance incomplete (conversion will fail closed): " + ex.Message); }
			if (!enabled)
			{
				if (queued.Count > 0)
				{
					FrameworkLog.Warn("KANIM2-OFF " + queued.Count + " folder(s) were added but Kanim2Loader.Enabled is " +
						"false; no kanim2 file is loaded");
				}
				return;
			}
			try
			{
				LoadAll(__instance);
			}
			catch (Exception e)
			{
				FrameworkLog.Error("KANIM2-ERROR the Animation pass failed: " + e);
			}
		}

		// KANIM2-BOOT: Stopwatch ticks per stage, summed over the Animation pass.
		private static long parseTicks, decodeTicks, packTicks, applyTicks, compileTicks;
		private static int bootFiles;

		private static void LoadAll(Manager manager)
		{
			LoadedCount = 0;
			SkippedCount = 0;
			SharedFiles = SharedPages = SharedGroups = SharedReused = 0;
			PlaceholderCount = 0;
			GpuPages = CpuPages = 0;
			CpuPageReason = null;
			DecodeReadbacks = 0;
			DecodeReadbackReason = null;
			SourceAtlases = 0;
			long measureStart = Kanim2Gpu.Ticks;
			ChooseMeasure();
			placeholderNames.Clear();
			ResetWatch();
			parseTicks = decodeTicks = packTicks = applyTicks = compileTicks = 0;
			bootFiles = 0;
			Stopwatch total = Stopwatch.StartNew();
			if (KAnimGroupFile.GetGroupFile() == null)
			{
				FrameworkLog.Error("KANIM2-ERROR the anim group file does not exist on the Animation pass; nothing loaded");
				return;
			}

			// The game's mod order and filter (KMod.Manager): that order decides every name clash.
			var mods = new List<Mod>();
			foreach (Mod mod in manager.mods)
			{
				if (mod.IsEnabledForActiveDlc())
				{
					mods.Add(mod);
				}
			}

			// Who already holds each name: the classic anim/<group>/<name>/ folders the game has just registered,
			// read the way Mod.LoadAnimation reads them (a folder counts once it has an _anim.bytes,
			// KAnimFile.Mod.IsValid). The last mod wins, as KAnimGroupFile.AddAnimMod's replace makes it.
			var classicLast = new Dictionary<string, int>();
			var failures = new List<Failed>();
			var classicByMod = new HashSet<string>();
			var candidates = new List<Candidate>();
			for (int order = 0; order < mods.Count; order++)
			{
				Mod mod = mods[order];
				foreach (string key in ClassicKeys(mod))
				{
					classicLast[key] = order;
					classicByMod.Add(order + "|" + key);
				}
				var dirs = new List<string>();
				string own = Path.GetFullPath(Path.Combine(mod.ContentPath, Folder));
				if (Directory.Exists(own))
				{
					dirs.Add(own);
				}
				foreach (Queued q in queued)
				{
					if (q.Mod != mod)
					{
						continue;
					}
					if (!Directory.Exists(q.Path))
					{
						FrameworkLog.Error("KANIM2-ERROR " + mod.title + ": added folder " + q.Path + " does not exist");
						continue;
					}
					if (!dirs.Exists(d => string.Equals(d, q.Path, StringComparison.OrdinalIgnoreCase)))
					{
						dirs.Add(q.Path);
					}
				}
				foreach (string dir in dirs)
				{
					WatchDir(mod, order, dir);
					foreach (string file in Kanim2Files(dir))
					{
						long t0 = Stopwatch.GetTimestamp();
						bootFiles++;
						Candidate c = Read(mod, order, file, out Failed bad);
						parseTicks += Stopwatch.GetTimestamp() - t0;
						if (c != null)
						{
							candidates.Add(c);
						}
						else
						{
							SkippedCount++;
							if (bad != null)
							{
								failures.Add(bad);
							}
						}
					}
				}
			}

			// Decide each name before calling the game.
			var winners = new Dictionary<string, Candidate>();
			var holderOrder = new Dictionary<string, int>();
			var holderWhat = new Dictionary<string, string>();
			var seenInMod = new HashSet<string>();
			foreach (Candidate c in candidates)
			{
				string tag = c.Key + " (" + c.Mod.title + ", " + c.File + ")";
				if (classicByMod.Contains(c.Order + "|" + c.Key))
				{
					FrameworkLog.Error("KANIM2-SKIP " + tag + ": the same mod also ships the classic anim/ form of " +
						"this name; ship one form");
					SkippedCount++;
					continue;
				}
				if (!seenInMod.Add(c.Order + "|" + c.Key))
				{
					FrameworkLog.Error("KANIM2-SKIP " + tag + ": the same mod already has a kanim2 file of this name");
					SkippedCount++;
					continue;
				}
				if (!holderOrder.ContainsKey(c.Key))
				{
					if (classicLast.TryGetValue(c.Key, out int classicOrder))
					{
						holderOrder[c.Key] = classicOrder;
						holderWhat[c.Key] = "the classic kanim of " + mods[classicOrder].title;
					}
					else if (Assets.TryGetAnim(new HashedString(c.Key), out KAnimFile existing))
					{
						holderOrder[c.Key] = -1;
						holderWhat[c.Key] = existing.mod == null ? "the stock kanim" : "a kanim another mod added";
					}
				}
				if (!holderOrder.TryGetValue(c.Key, out int holder))
				{
					winners[c.Key] = c;
					holderOrder[c.Key] = c.Order;
					holderWhat[c.Key] = "the kanim2 of " + c.Mod.title;
					continue;
				}
				if (!c.Doc.Override)
				{
					FrameworkLog.Error("KANIM2-SKIP " + tag + ": the name is taken by " + holderWhat[c.Key] +
						", which is kept; add override: true to replace it");
					SkippedCount++;
					continue;
				}
				if (c.Order <= holder)
				{
					FrameworkLog.Warn("KANIM2-SKIP " + tag + ": override: true, but " + holderWhat[c.Key] +
						" is later in the load order and wins");
					SkippedCount++;
					continue;
				}
				if (winners.TryGetValue(c.Key, out Candidate beaten))
				{
					FrameworkLog.Warn("KANIM2-SKIP " + c.Key + " (" + beaten.Mod.title + ", " + beaten.File +
						"): overridden by the later " + c.Mod.title);
					SkippedCount++;
				}
				else
				{
					FrameworkLog.Info("KANIM2-OVERRIDE " + tag + " replaces " + holderWhat[c.Key]);
				}
				winners[c.Key] = c;
				holderOrder[c.Key] = c.Order;
				holderWhat[c.Key] = "the kanim2 of " + c.Mod.title;
			}

			// K3 2(b): the atlas: pack winners share pages and batch groups; the rest register one group per file.
			Dictionary<Candidate, SharedSlot> shared = SharePages ? PlanShared(candidates, winners) : null;
			var registered = new HashSet<string>();
			foreach (Candidate c in candidates)
			{
				if (winners.TryGetValue(c.Key, out Candidate w) && ReferenceEquals(w, c))
				{
					SharedSlot slot = null;
					if (shared != null)
					{
						shared.TryGetValue(c, out slot);
					}
					if (Register(c, slot))
					{
						LoadedCount++;
						registered.Add(c.Key);
						Own(c.File, c.Key, c.Doc);
					}
					else
					{
						SkippedCount++;
						failures.Add(FailedFrom(c.Doc, c.File, c.Key + " (" + c.Mod.title + ", " + c.File + ")"));
					}
				}
			}
			Placeholders(failures, registered, classicLast);
			StartWatch();
			FrameworkLog.Info("KANIM2 loaded " + LoadedCount + ", skipped " + SkippedCount + ", placeholders " + PlaceholderCount +
				" (" + mods.Count + " mods scanned)");
			FrameworkLog.Info("KANIM2-BOOT files=" + bootFiles + " ms=" + Ms(total.ElapsedTicks) + " parse=" + Ms(parseTicks) +
				" decode=" + Ms(decodeTicks) + " pack=" + Ms(packTicks) + " apply=" + Ms(applyTicks) + " compile=" +
				Ms(compileTicks) + " gpuPages=" + GpuPages + " cpuPages=" + CpuPages +
				(CpuPageReason == null ? "" : " (" + CpuPageReason + ")") + " measure=" + Ms(Kanim2Gpu.Ticks - measureStart) +
				" gpuMeasure=" + GpuMeasure + (GpuMeasureReason == null ? "" : " (" + GpuMeasureReason + ")") + " readbacks=" +
				DecodeReadbacks + (DecodeReadbackReason == null ? "" : " (" + DecodeReadbackReason + ")") + " dispatches=" +
				Kanim2Gpu.Dispatches + " gets=" + Kanim2Gpu.Readbacks + " srcAtlases=" + SourceAtlases + " " + Kanim2Gpu.Split());
			MeasureMs = (Kanim2Gpu.Ticks - measureStart) * 1000.0 / Stopwatch.Frequency;
			if (AnimDrive.DrivenAnims > 0)
			{
				FrameworkLog.Info("KANIM2-DRIVE " + AnimDrive.DrivenAnims + " drive: sim anim(s); " + AnimDrive.Summary());
			}
		}

		/// <summary>GPU measure: picks the pass's pixel ops once (see <see cref="GpuMeasure"/>). The kernels load once
		/// per process (ShaderBundles' cache); a pass after a failed load tries again and logs the reason again.</summary>
		private static void ChooseMeasure()
		{
			CopyTextureSupport need = CopyTextureSupport.Basic | CopyTextureSupport.TextureToRT | CopyTextureSupport.RTToTexture;
			string why = null;
			if ((SystemInfo.copyTextureSupport & need) != need)
			{
				why = "copyTextureSupport " + SystemInfo.copyTextureSupport;
			}
			else if (gpu == null)
			{
				gpu = Kanim2Gpu.TryCreate(SourceAt, out why);
			}
			GpuMeasure = why == null && gpu != null;
			GpuMeasureReason = GpuMeasure ? null : why;
			if (!GpuMeasure)
			{
				FrameworkLog.Info("KANIM2-MEASURE cpu (" + why + "): trim, hash and dedupe read the decoded pixels back");
			}
		}

		private static IKanim2PixelOps Ops => GpuMeasure ? gpu : null;

		private static string Ms(long ticks)
		{
			return (ticks * 1000.0 / Stopwatch.Frequency).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
		}

        private static void CaptureClassicOwners(Manager manager)
        {
            foreach (Mod mod in manager.mods)
            {
                string anim = Path.Combine(mod.ContentPath, "anim");
                if (!mod.IsEnabledForActiveDlc() || !Directory.Exists(anim)) continue;
                foreach (string group in Directory.GetDirectories(anim))
                    foreach (string folder in Directory.GetDirectories(group))
                    {
                        string key = Path.GetFileName(folder) + "_kanim";
                        if (!Assets.TryGetAnim(new HashedString(key), out KAnimFile file) || file?.mod == null) continue;
                        string[] bytes = Directory.GetFiles(folder, "*.bytes").Where(f => !Path.GetFileName(f).StartsWith("._", StringComparison.Ordinal)).ToArray();
                        string build = bytes.FirstOrDefault(f => f.EndsWith("_build.bytes", StringComparison.Ordinal));
                        string animation = bytes.FirstOrDefault(f => f.EndsWith("_anim.bytes", StringComparison.Ordinal));
                        if (build == null || animation == null) continue;
                        if (File.ReadAllBytes(build).SequenceEqual(file.mod.build) && File.ReadAllBytes(animation).SequenceEqual(file.mod.anim))
                            classicOwners[key] = System.Tuple.Create(mod, file, Path.GetFullPath(folder));
                    }
            }
        }

		private static IEnumerable<string> ClassicKeys(Mod mod)
		{
			string anim = Path.Combine(mod.ContentPath, "anim");
			if (!Directory.Exists(anim))
			{
				yield break;
			}
			foreach (string group in Directory.GetDirectories(anim))
			{
				foreach (string dir in Directory.GetDirectories(group))
				{
					bool hasAnim = false;
					foreach (string f in Directory.GetFiles(dir, "*.bytes"))
					{
						string n = Path.GetFileName(f);
						if (!n.StartsWith("._") && Path.GetFileNameWithoutExtension(n).EndsWith("_anim"))
						{
							hasAnim = true;
							break;
						}
					}
					if (hasAnim)
					{
						yield return Path.GetFileName(dir) + "_kanim";
					}
				}
			}
		}

		private static List<string> Kanim2Files(string dir)
		{
			var files = new List<string>();
			foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
			{
				string n = Path.GetFileName(f).ToLowerInvariant();
				if (!n.StartsWith("._") && (n.EndsWith(".kanim2.yaml") || n.EndsWith(".kanim2.yml") ||
					n.EndsWith(".kanim2.json")))
				{
					files.Add(f);
				}
			}
			files.Sort(StringComparer.Ordinal);
			return files;
		}

		private static Candidate Read(Mod mod, int order, string file, out Failed failed)
		{
			failed = null;
			string dir = Path.GetDirectoryName(file);
			string tag = mod.title + ", " + file;
			var diags = new List<Kanim2Diagnostic>();
			Kanim2File doc = null;
			try
			{
				doc = Kanim2Schema.Parse(File.ReadAllText(file), diags);
				if (doc != null)
				{
					Kanim2Validator.Validate(doc, rel =>
						Kanim2Png.TryReadSize(Path.Combine(dir, rel), out int w, out int h) ? new[] { w, h } : null, diags);
				}
			}
			catch (Exception e)
			{
				FrameworkLog.Error("KANIM2-SKIP " + tag + ": cannot be read: " + e.Message);
				failed = FailedFrom(doc, file, tag);
				return null;
			}
			if (Report(tag, diags) || doc == null)
			{
				FrameworkLog.Error("KANIM2-SKIP " + tag + ": the file has errors");
				failed = FailedFrom(doc, file, tag);
				return null;
			}
			if (doc.RequiresDlc.Count > 0 && !DlcManager.IsAllContentSubscribed(doc.RequiresDlc))
			{
				FrameworkLog.Info("KANIM2-SKIP " + doc.Name + " (" + tag + "): requires_dlc not active");
				return null;
			}
			foreach (string dlc in doc.ForbidDlc)
			{
				if (DlcManager.IsContentSubscribed(dlc))
				{
					FrameworkLog.Info("KANIM2-SKIP " + doc.Name + " (" + tag + "): forbid_dlc " + dlc + " is active");
					return null;
				}
			}
			return new Candidate { Mod = mod, Order = order, File = file, Dir = dir, Doc = doc, Key = doc.Name + "_kanim" };
		}

		/// <summary>K3 2(b): packs the atlas: pack winners without override: true with Kanim2Pack.PackShared, makes
		/// one texture per shared page and declares the AddTextures prefix; null (every file registers alone) when
		/// fewer than two files could share or the prefix cannot be applied, as a shared page added twice to one
		/// group without it mis-indexes the second file (KGlobalAnimParser, KAnimBatch).</summary>
		private static Dictionary<Candidate, SharedSlot> PlanShared(List<Candidate> candidates, Dictionary<string, Candidate> winners)
		{
			var inputs = new List<Kanim2Pack.SharedInput>();
			var owner = new Dictionary<Kanim2Pack.SharedInput, Candidate>();
			long decoded = 0;
			foreach (Candidate c in candidates)
			{
				if (!winners.TryGetValue(c.Key, out Candidate w) || !ReferenceEquals(w, c) || c.Doc.Atlas != "pack" || c.Doc.Override)
				{
					continue;
				}
				var errors = new Dictionary<string, string>();
				string dir = c.Dir;
				var input = new Kanim2Pack.SharedInput
				{
					Doc = c.Doc,
					Load = rel =>
					{
						long t0 = Stopwatch.GetTimestamp();
						try
						{
							Kanim2Image img = Decode(Path.Combine(dir, rel), out string why);
							if (img == null)
							{
								errors[rel] = why;
							}
							return img;
						}
						finally
						{
							decoded += Stopwatch.GetTimestamp() - t0;
						}
					},
					LoadError = rel => errors.TryGetValue(rel, out string e) ? e : null,
				};
				inputs.Add(input);
				owner[input] = c;
			}
			if (inputs.Count < 2)
			{
				return null;
			}
			if (!texturesPatched)
			{
				if (!PatchTable.Declare(PatchTable.OwnerOf(typeof(Kanim2Loader).Assembly), typeof(KBatchGroupData),
					nameof(KBatchGroupData.AddTextures), null, PatchKind.Prefix, typeof(Kanim2Loader), nameof(AddTexturesPrefix),
					PatchFlags.None))
				{
					FrameworkLog.Error("KANIM2-ERROR KBatchGroupData.AddTextures could not be patched; kanim2 files do not " +
						"share pages (one batch group each)");
					return null;
				}
				texturesPatched = true;
			}
			long tp = Stopwatch.GetTimestamp();
			var diags = new List<Kanim2Diagnostic>();
			Kanim2Pack.SharedPlan plan = Kanim2Pack.PackShared(inputs, Kanim2Pack.DefaultSharedPagesPerGroup, diags, Ops);
			long spent = Stopwatch.GetTimestamp() - tp;
			decodeTicks += decoded;
			packTicks += spent - decoded;
			Report("shared pages", diags);
			// A same-named symbol at different indices in one group makes Klei's
			// by-name tint/scale/hide hit the wrong slot; Kanim2Params is not affected. "ui" is the build-menu symbol.
			foreach (string line in Kanim2Pack.IndexCollisions(plan, new[] { "ui" }))
			{
				FrameworkLog.Warn("KANIM2-WARN shared " + line + " (Klei's by-name tint/scale/hide of it reaches the first file's slot)");
			}
			long ta = Stopwatch.GetTimestamp();
			var textures = new List<Texture2D>();
			foreach (Kanim2Pack.SharedPage page in plan.Pages)
			{
				Texture2D t = PageTexture(page.W, page.H, page.Image, page.Placements);
				sharedTextures.Add(t);
				textures.Add(t);
			}
			ReleaseSources();
			applyTicks += Stopwatch.GetTimestamp() - ta;
			var slots = new Dictionary<Candidate, SharedSlot>();
			foreach (Kanim2Pack.SharedFile f in plan.Files)
			{
				slots[owner[f.Input]] = new SharedSlot { File = f, Page = textures[f.Page], PageIndex = f.Page, Group = f.Group };
			}
			SharedPages = plan.Pages.Count;
			SharedGroups = plan.Pages.Count == 0 ? 0 : plan.Pages[plan.Pages.Count - 1].Group + 1;
			var pageSizes = new List<string>();
			foreach (Kanim2Pack.SharedPage page in plan.Pages)
			{
				pageSizes.Add(page.W + "x" + page.H + "@" + SharedGroupId(page.Group));
			}
			FrameworkLog.Info("KANIM2-SHARE " + plan.Files.Count + " of " + inputs.Count + " atlas: pack file(s) on " +
				plan.Pages.Count + " shared page(s) in " + SharedGroups + " group(s) [" + string.Join(" ", pageSizes.ToArray()) +
				"]; " + plan.Solo.Count + " packed alone");
			return slots;
		}

		/// <summary>The one change to stock loading (K3 2(b), R5 PatchTable prefix): when a build's texture list is a
		/// single shared page its group already holds at index j, the build points at j (Build.textureStartIdx, read by
		/// KAnim's GetTexture, and textureStartIndex, read by KGlobalAnimParser for every frame's buildImageIdx)
		/// and the page is not appended again (KBatchGroupData). Any other list --
		/// every stock and classic mod texture -- runs the original untouched.</summary>
		private static bool AddTexturesPrefix(KBatchGroupData __instance, List<Texture2D> buildtextures)
		{
			if (buildtextures == null || buildtextures.Count != 1 || !sharedTextures.Contains(buildtextures[0]))
			{
				return true;
			}
			int j = __instance.textures.IndexOf(buildtextures[0]);
			if (j < 0 || __instance.builds.Count == 0)
			{
				return true;
			}
			KAnim.Build build = __instance.builds[__instance.builds.Count - 1];
			build.textureStartIdx = j;
			__instance.textureStartIndex[build.fileHash] = j;
			SharedReused++;
			return false;
		}

		private static bool Register(Candidate c, SharedSlot slot)
		{
			string tag = c.Key + " (" + c.Mod.title + ", " + c.File + ")";
			KAnimFile.Mod anim = BuildMod(c, slot, tag);
			if (anim == null)
			{
				return false;
			}
			try
			{
				if (slot != null)
				{
					AddSharedKAnimMod(c.Key, anim, SharedGroupId(slot.Group));
					SharedFiles++;
				}
				else
				{
					ModUtil.AddKAnimMod(c.Key, anim);
				}
				// drive: sim anims keep their time on the sim step (AnimDrive).
				foreach (Kanim2Anim a in c.Doc.Anims)
				{
					if (a.Drive == "sim")
					{
						AnimDrive.AddAnim(c.Key, a.Name);
						// Its frame events fire in the AnimDrive step.
						Kanim2Events.AddAnim(c.Key, a);
					}
					else if (a.Events.Count > 0)
					{
						FrameworkLog.Warn("KANIM2-WARN events not fired " + c.Key + "." + a.Name + " (" + a.Events.Count +
							" event(s); render anim: events fire on the sim tick, drive: sim, only)");
					}
				}
				// params:/bind: (Kanim2Params attaches on the controller's LoadAnims).
				Kanim2Params.AddFile(c.Key, c.Doc);
				// Offset / rotation / stretch bindings draw with the kanim2 shader variant in this group.
				Kanim2Xform.AddFile(slot != null ? SharedGroupId(slot.Group) : c.Key, c.Doc);
			}
			catch (Exception e)
			{
				FrameworkLog.Error("KANIM2-SKIP " + tag + ": " + e.Message);
				return false;
			}
			FrameworkLog.Info("KANIM2-LOAD " + tag + ": " + anim.textures.Count + " page(s)" +
				(slot != null ? " (shared page " + slot.PageIndex + ", group " + SharedGroupId(slot.Group) + ")" : "") +
				", build " + anim.build.Length + " B, anim " + anim.anim.Length + " B");
			return true;
		}

		// The triplet of c: its pages (the shared page when slot is set, packed pages for atlas: pack, else its keep
		// pages loaded as the game loads a mod PNG) and the compiled build and anim bytes. Null, logged, on any failure.
		private static KAnimFile.Mod BuildMod(Candidate c, SharedSlot slot, string tag)
		{
			Kanim2File doc = c.Doc;
			var diags = new List<Kanim2Diagnostic>();
			var anim = new KAnimFile.Mod();
			try
			{
				var sizes = new List<int[]>();
				if (slot != null)
				{
					doc = slot.File.Keep;
					anim.textures.Add(slot.Page);
					sizes.Add(new[] { slot.Page.width, slot.Page.height });
				}
				else if (doc.Atlas == "pack")
				{
					if (!PackPages(c, tag, diags, anim, sizes, out doc))
					{
						return null;
					}
				}
				else
				{
					foreach (string page in doc.Pages)
					{
						string path = Path.Combine(c.Dir, page);
						long t0 = Stopwatch.GetTimestamp();
						var texture = new Texture2D(2, 2);
						bool loaded = File.Exists(path) && ModSprites.LoadImage(texture, File.ReadAllBytes(path));
						decodeTicks += Stopwatch.GetTimestamp() - t0;
						if (!loaded)
						{
							FrameworkLog.Error("KANIM2-SKIP " + tag + ": page " + page + " cannot be loaded");
							return null;
						}
						anim.textures.Add(texture);
						sizes.Add(new[] { texture.width, texture.height });
					}
				}
				long t1 = Stopwatch.GetTimestamp();
				bool compiled = Kanim2Convert.Compile(doc, i => i >= 0 && i < sizes.Count ? sizes[i] : null, diags,
					out KanimBytes.Build build, out KanimBytes.Anim bank);
				bool errors = Report(tag, diags);
				if (!compiled || errors)
				{
					FrameworkLog.Error("KANIM2-SKIP " + tag + ": does not compile");
					return null;
				}
				anim.build = KanimBytes.WriteBuild(build);
				anim.anim = KanimBytes.WriteAnim(bank);
				compileTicks += Stopwatch.GetTimestamp() - t1;
			}
			catch (Exception e)
			{
				FrameworkLog.Error("KANIM2-SKIP " + tag + ": " + e.Message);
				return null;
			}
			return anim;
		}

		// The name and anims of a file skipped for an error: the document's when parsing got that far, else the file
		// name without .kanim2.yaml/.yml/.json (logged as such); null when neither gives a name.
		private static Failed FailedFrom(Kanim2File doc, string file, string tag)
		{
			var f = new Failed { Tag = tag, Anims = new List<string>(), File = file, Doc = doc };
			if (doc != null && !string.IsNullOrEmpty(doc.Name))
			{
				f.Key = doc.Name + "_kanim";
				foreach (Kanim2Anim a in doc.Anims)
				{
					f.Anims.Add(a.Name);
				}
				return f;
			}
			string n = Path.GetFileName(file);
			foreach (string ext in new[] { ".kanim2.yaml", ".kanim2.yml", ".kanim2.json" })
			{
				if (n.Length > ext.Length && n.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
				{
					f.Key = n.Substring(0, n.Length - ext.Length) + "_kanim";
					f.FromFileName = true;
					return f;
				}
			}
			return null;
		}

		// One placeholder per failed name nothing holds: no kanim2 registered it in this pass, no classic
		// anim/ folder of any mod has it, and the game has no anim of that name (stock or another mod's).
		private static void Placeholders(List<Failed> failures, HashSet<string> registered, Dictionary<string, int> classicLast)
		{
			var byKey = new Dictionary<string, Failed>();
			var order = new List<string>();
			foreach (Failed f in failures)
			{
				if (f == null || registered.Contains(f.Key) || classicLast.ContainsKey(f.Key) ||
					Assets.TryGetAnim(new HashedString(f.Key), out KAnimFile _))
				{
					continue;
				}
				if (byKey.TryGetValue(f.Key, out Failed first))
				{
					first.Anims.AddRange(f.Anims);
					continue;
				}
				byKey[f.Key] = f;
				order.Add(f.Key);
			}
			foreach (string key in order)
			{
				Failed f = byKey[key];
				try
				{
					Kanim2File doc = Kanim2Placeholder.Make(key.Substring(0, key.Length - "_kanim".Length), f.Anims);
					var diags = new List<Kanim2Diagnostic>();
					int[] size = { Kanim2Placeholder.PageSize, Kanim2Placeholder.PageSize };
					if (!Kanim2Convert.Compile(doc, i => i == 0 ? size : null, diags, out KanimBytes.Build build,
						out KanimBytes.Anim bank) || Report(f.Tag, diags))
					{
						FrameworkLog.Error("KANIM2-ERROR placeholder " + key + " does not compile");
						continue;
					}
					var anim = new KAnimFile.Mod();
					anim.textures.Add(ToTexture(new Kanim2Image(Kanim2Placeholder.PageSize, Kanim2Placeholder.PageSize,
						Kanim2Placeholder.PagePixels())));
					anim.build = KanimBytes.WriteBuild(build);
					anim.anim = KanimBytes.WriteAnim(bank);
					ModUtil.AddKAnimMod(key, anim);
					placeholderNames.Add(key);
					PlaceholderCount++;
					Own(f.File, key, f.Doc);
					FrameworkLog.Warn("KANIM2-PLACEHOLDER " + key + " for " + f.Tag + (f.FromFileName ? " (name from the file name)" : "") +
						": magenta, anims " + string.Join(",", bank.Banks.ConvertAll(b => b.Name).ToArray()));
				}
				catch (Exception e)
				{
					FrameworkLog.Error("KANIM2-ERROR placeholder " + key + ": " + e.Message);
				}
			}
		}

		/// <summary>ModUtil.AddKAnimMod with the group id given instead of AnimCommandFile's DontGroup
		/// name (the kanim's own): the first file of a group creates it in KAnimGroupFile, the rest join
		/// it.</summary>
		private static void AddSharedKAnimMod(string name, KAnimFile.Mod anim, string groupId)
		{
			KAnimFile file = ScriptableObject.CreateInstance<KAnimFile>();
			file.mod = anim;
			file.name = name;
			var command = new AnimCommandFile();
			var group = new KAnimGroupFile.GroupFile();
			group.groupID = groupId;
			group.commandDirectory = "assets/" + name;
			command.AddGroupFile(group);
			if (KAnimGroupFile.GetGroupFile().AddAnimMod(group, command, file) == KAnimGroupFile.AddModResult.Added)
			{
				Assets.ModLoadedKAnims.Add(file);
			}
		}

		// atlas: pack. Every source PNG is decoded by LoadImage as the game decodes a mod PNG (KMod.Mod), into a
		// mip-free Texture2D (only mip 0 is read), and read back top-down; Kanim2Pack places the frames; each page becomes a Texture2D in the
		// format and mip chain LoadImage gives an RGBA PNG (ARGB32, mipChain true), name left empty so KAnimBatch's streamed-texture swap never matches it.
		// On success keep is the packed atlas: keep document, and anim.textures / sizes hold its pages.
		private static bool PackPages(Candidate c, string tag, List<Kanim2Diagnostic> diags, KAnimFile.Mod anim,
			List<int[]> sizes, out Kanim2File keep)
		{
			var errors = new Dictionary<string, string>();
			long decodedInPack = 0;
			Kanim2Image Load(string rel)
			{
				long t0 = Stopwatch.GetTimestamp();
				try
				{
					return Decode(Path.Combine(c.Dir, rel), out string why) ?? Fail(rel, why);
				}
				finally
				{
					decodedInPack += Stopwatch.GetTimestamp() - t0;
				}
			}
			Kanim2Image Fail(string rel, string why)
			{
				errors[rel] = why;
				return null;
			}

			long tp = Stopwatch.GetTimestamp();
			bool packed = Kanim2Pack.Pack(c.Doc, Load, rel => errors.TryGetValue(rel, out string e) ? e : null, diags,
				Ops, out keep, out List<Kanim2Pack.Page> pages);
			long spent = Stopwatch.GetTimestamp() - tp;
			decodeTicks += decodedInPack;
			packTicks += spent - decodedInPack;
			if (Report(tag, diags) || !packed)
			{
				ReleaseSources();
				FrameworkLog.Error("KANIM2-SKIP " + tag + ": does not pack");
				return false;
			}
			long ta = Stopwatch.GetTimestamp();
			foreach (Kanim2Pack.Page page in pages)
			{
				anim.textures.Add(PageTexture(page.W, page.H, page.Image, page.Placements));
				sizes.Add(new[] { page.W, page.H });
			}
			ReleaseSources();
			applyTicks += Stopwatch.GetTimestamp() - ta;
			return true;
		}

		/// <summary>A PNG decoded by Unity's LoadImage, as RGBA rows top-down (row 0 = the top, as Kanim2Image holds
		/// it; GetPixels32 is bottom-up). Null with a reason when the file is missing or LoadImage refuses it.</summary>
		internal static Kanim2Image Decode(string path, out string why)
		{
			why = null;
			if (!File.Exists(path))
			{
				why = "no such file";
				return null;
			}
			// No mip chain: only mip 0 is read back, so the default Texture2D(2, 2) (mipChain true) only made LoadImage
			// build and upload mips nobody reads (decode ~105 ns/px). Mip 0 is the same pixels.
			var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
			try
			{
				if (!ModSprites.LoadImage(texture, File.ReadAllBytes(path)))
				{
					why = "LoadImage refused it";
					return null;
				}
				int w = texture.width, h = texture.height;
				// With GPU measure the pixels stay on the GPU; the layout reads
				// them through Kanim2Gpu. A format other than the page's (ARGB32) is read back and uploaded as an ARGB32
				// copy, so every source the kernels and CopyTexture see has one format.
				if (GpuMeasure && texture.format == TextureFormat.ARGB32)
				{
					// Not bound yet (a host may not have uploaded it yet); SourceAt copies it into an atlas (5.10).
					Kanim2Image sized = Kanim2Image.SizeOnly(w, h);
					pending.Add(new KeyValuePair<Kanim2Image, Texture2D>(sized, texture));
					texture = null;
					return sized;
				}
				Color32[] px = texture.GetPixels32();
				var rgba = new byte[w * h * 4];
				for (int i = 0; i < px.Length; i++)
				{
					rgba[i * 4] = px[i].r;
					rgba[i * 4 + 1] = px[i].g;
					rgba[i * 4 + 2] = px[i].b;
					rgba[i * 4 + 3] = px[i].a;
				}
				Kanim2Image.FlipRows(rgba, w, h);
				var img = new Kanim2Image(w, h, rgba);
				if (GpuMeasure)
				{
					DecodeReadbacks++;
					if (DecodeReadbackReason == null)
					{
						DecodeReadbackReason = "format " + texture.format;
					}
					sources[img] = SourceTexture(img);
					return img;
				}
				// GPU page path: the decoded texture stays until its pages are built (ReleaseSources).
				sources[img] = texture;
				texture = null;
				return img;
			}
			finally
			{
				if (texture != null)
				{
					UnityEngine.Object.Destroy(texture);
				}
			}
		}

		// Every decoded source texture, by the Kanim2Image it was read into (reference
		// keys: Kanim2Image has no Equals), kept until the pages that place it are built.
		private static readonly Dictionary<Kanim2Image, Texture2D> sources = new Dictionary<Kanim2Image, Texture2D>();

		// Source atlas: a GPU-measure decode stays
		// a CPU-only texture in pending (a host may defer a texture upload to its first bind, so
		// ~2000 sources would each pay one first use inside a measure GetData). The first
		// SourceAt copies every pending source into shelf-packed atlas textures, one upload each.
		private static readonly List<KeyValuePair<Kanim2Image, Texture2D>> pending = new List<KeyValuePair<Kanim2Image, Texture2D>>();
		private static readonly Dictionary<Kanim2Image, Kanim2Gpu.Placed> placed = new Dictionary<Kanim2Image, Kanim2Gpu.Placed>();
		private static readonly List<Texture2D> atlases = new List<Texture2D>();

		/// <summary>Source atlases built this pass (KANIM2-BOOT srcAtlases=).</summary>
		internal static int SourceAtlases { get; private set; }

		private struct Slot
		{
			public Kanim2Image Img;
			public Texture2D Tex;
			public int X, Y;
		}

		/// <summary>Where a decoded source's pixels sit on the GPU: in an atlas (GPU measure), or its own texture at 0, 0;
		/// Tex null when it has none.</summary>
		internal static Kanim2Gpu.Placed SourceAt(Kanim2Image img)
		{
			if (pending.Count > 0)
			{
				SealPending();
			}
			if (placed.TryGetValue(img, out Kanim2Gpu.Placed p))
			{
				return p;
			}
			return sources.TryGetValue(img, out Texture2D t) ? new Kanim2Gpu.Placed(t, 0, 0) : default(Kanim2Gpu.Placed);
		}

		// Shelf packing, tallest first, into atlases no larger than max x max; a source larger than max keeps its own
		// texture. Only placement changes: the pixels are copied byte for byte.
		private static void SealPending()
		{
			int max = Math.Min(SystemInfo.maxTextureSize, 4096);
			var todo = new List<KeyValuePair<Kanim2Image, Texture2D>>(pending);
			pending.Clear();
			long area = 0;
			int widest = 1;
			foreach (KeyValuePair<Kanim2Image, Texture2D> kv in todo)
			{
				if (kv.Key.W <= max && kv.Key.H <= max)
				{
					area += (long)kv.Key.W * kv.Key.H;
					widest = Math.Max(widest, kv.Key.W);
				}
			}
			todo.Sort((p, q) => q.Key.H != p.Key.H ? q.Key.H.CompareTo(p.Key.H) : q.Key.W.CompareTo(p.Key.W));
			int aw = Math.Min(max, Math.Max(widest, (int)Math.Ceiling(Math.Sqrt(area * 1.1))));
			var shelf = new List<Slot>();
			int x = 0, y = 0, rowH = 0;
			foreach (KeyValuePair<Kanim2Image, Texture2D> kv in todo)
			{
				int w = kv.Key.W, h = kv.Key.H;
				if (w > max || h > max)
				{
					sources[kv.Key] = kv.Value;
					continue;
				}
				if (x + w > aw)
				{
					y += rowH;
					x = 0;
					rowH = 0;
				}
				if (y + h > max)
				{
					BuildAtlas(shelf, aw, y);
					shelf.Clear();
					x = y = rowH = 0;
				}
				shelf.Add(new Slot { Img = kv.Key, Tex = kv.Value, X = x, Y = y });
				x += w;
				rowH = Math.Max(rowH, h);
			}
			if (shelf.Count > 0)
			{
				BuildAtlas(shelf, aw, y + rowH);
			}
		}

		// One atlas: each source's raw ARGB32 rows (bottom-up, as Unity holds them) at its slot, one upload. A source
		// whose raw data is short keeps its own texture.
		private static void BuildAtlas(List<Slot> shelf, int aw, int ah)
		{
			var bytes = new byte[aw * ah * 4];
			var atlas = new Texture2D(aw, ah, TextureFormat.ARGB32, false);
			foreach (Slot s in shelf)
			{
				int w = s.Img.W, h = s.Img.H;
				byte[] raw = s.Tex.GetRawTextureData();
				if (raw.Length < w * h * 4)
				{
					sources[s.Img] = s.Tex;
					continue;
				}
				int bottom = ah - s.Y - h;
				for (int r = 0; r < h; r++)
				{
					Buffer.BlockCopy(raw, r * w * 4, bytes, ((bottom + r) * aw + s.X) * 4, w * 4);
				}
				placed[s.Img] = new Kanim2Gpu.Placed(atlas, s.X, s.Y);
				UnityEngine.Object.Destroy(s.Tex);
			}
			atlas.LoadRawTextureData(bytes);
			atlas.Apply(false, false);
			atlases.Add(atlas);
			SourceAtlases++;
		}

		private static void ReleaseSources()
		{
			foreach (Texture2D t in sources.Values)
			{
				UnityEngine.Object.Destroy(t);
			}
			sources.Clear();
			foreach (KeyValuePair<Kanim2Image, Texture2D> kv in pending)
			{
				UnityEngine.Object.Destroy(kv.Value);
			}
			pending.Clear();
			foreach (Texture2D t in atlases)
			{
				UnityEngine.Object.Destroy(t);
			}
			atlases.Clear();
			placed.Clear();
		}

		/// <summary>A packed page: composed on the GPU when the device copies to and from render
		/// textures and every source has the page's TextureFormat, otherwise <see cref="ToTexture"/>. Either way a
		/// Texture2D(w, h, ARGB32, true), the format and mip chain LoadImage gives an RGBA PNG.</summary>
		internal static Texture2D PageTexture(int pw, int ph, Kanim2Image img, List<Kanim2Pack.Placement> placements)
		{
			CopyTextureSupport need = CopyTextureSupport.Basic | CopyTextureSupport.TextureToRT | CopyTextureSupport.RTToTexture;
			string why = null;
			if ((SystemInfo.copyTextureSupport & need) != need)
			{
				why = "copyTextureSupport " + SystemInfo.copyTextureSupport;
			}
			var page = why == null ? new Texture2D(pw, ph, TextureFormat.ARGB32, true) : null;
			if (why == null)
			{
				foreach (Kanim2Pack.Placement pl in placements)
				{
					Texture2D src = SourceAt(pl.Source).Tex;
					if (src == null)
					{
						why = "a placed source has no decoded texture";
						break;
					}
					// TextureFormat, not graphicsFormat: some hosts have no Texture.graphicsFormat
					// (MissingMethodException).
					if (src.format != page.format)
					{
						why = "format: source " + src.format + ", page " + page.format;
						break;
					}
				}
			}
			if (why != null)
			{
				if (page != null)
				{
					UnityEngine.Object.Destroy(page);
				}
				CpuPages++;
				if (CpuPageReason == null)
				{
					CpuPageReason = why;
				}
				if (img == null)
				{
					// A GPU-measure page has no CPU pixels to fall back on; it cannot happen with the checks
					// ChooseMeasure and Decode make, and is never silent.
					FrameworkLog.Error("KANIM2-ERROR a GPU-measured page cannot be built on the GPU (" + why + "); it is left blank");
					return new Texture2D(pw, ph, TextureFormat.ARGB32, true);
				}
				return ToTexture(img);
			}
			var rt = new RenderTexture(pw, ph, 0, RenderTextureFormat.ARGB32, page.mipmapCount)
			{
				useMipMap = page.mipmapCount > 1,
				autoGenerateMips = false,
				filterMode = page.filterMode,
				wrapMode = page.wrapMode,
			};
			rt.Create();
			RenderTexture before = RenderTexture.active;
			try
			{
				RenderTexture.active = rt;
				GL.Clear(false, true, new Color(0f, 0f, 0f, 0f));
				RenderTexture.active = before;
				foreach (Kanim2Pack.Placement pl in placements)
				{
					Kanim2Gpu.Placed at = SourceAt(pl.Source);
					Texture2D src = at.Tex;
					int sh = src.height, x = pl.DstX, y = pl.DstY, w = pl.W, h = pl.H;
					// Top-down rects (offset by the source's place in its atlas, 5.10) to Unity's bottom-up rows on both
					// sides (no flip).
					void Copy(int sx, int sy, int cw, int ch, int dx, int dy)
					{
						Graphics.CopyTexture(src, 0, 0, at.X + sx, sh - (at.Y + sy) - ch, cw, ch, rt, 0, 0, dx, ph - dy - ch);
					}
					Copy(pl.SrcX, pl.SrcY, w, h, x, y);
					// Kanim2Pack.Extrude: the border columns pad times outward, then the top and bottom rows (with the
					// corner pixels the columns put there) pad times outward. Taken from the source, never from rt
					// itself, so no copy reads and writes one texture.
					for (int k = 1; k <= pl.Pad; k++)
					{
						Copy(pl.SrcX, pl.SrcY, 1, h, x - k, y);
						Copy(pl.SrcX + w - 1, pl.SrcY, 1, h, x + w - 1 + k, y);
					}
					for (int k = 1; k <= pl.Pad; k++)
					{
						Copy(pl.SrcX, pl.SrcY, w, 1, x, y - k);
						Copy(pl.SrcX, pl.SrcY + h - 1, w, 1, x, y + h - 1 + k);
						for (int j = 1; j <= pl.Pad; j++)
						{
							Copy(pl.SrcX, pl.SrcY, 1, 1, x - j, y - k);
							Copy(pl.SrcX + w - 1, pl.SrcY, 1, 1, x + w - 1 + j, y - k);
							Copy(pl.SrcX, pl.SrcY + h - 1, 1, 1, x - j, y + h - 1 + k);
							Copy(pl.SrcX + w - 1, pl.SrcY + h - 1, 1, 1, x + w - 1 + j, y + h - 1 + k);
						}
					}
				}
				if (rt.useMipMap)
				{
					rt.GenerateMips();
				}
				for (int m = 0; m < page.mipmapCount; m++)
				{
					Graphics.CopyTexture(rt, 0, m, page, 0, m);
				}
			}
			finally
			{
				RenderTexture.active = before;
				rt.Release();
				UnityEngine.Object.Destroy(rt);
			}
			GpuPages++;
			return page;
		}

		/// <summary>GPU measure: a decoded source read back (not ARGB32) as an ARGB32 texture without mips, so the
		/// kernels and CopyTexture read it like every other source.</summary>
		private static Texture2D SourceTexture(Kanim2Image img)
		{
			int w = img.W, h = img.H;
			var px = new Color32[w * h];
			byte[] s = img.Rgba;
			for (int y = 0; y < h; y++)
			{
				int src = (h - 1 - y) * w * 4, dst = y * w;
				for (int x = 0; x < w; x++, src += 4)
				{
					px[dst + x] = new Color32(s[src], s[src + 1], s[src + 2], s[src + 3]);
				}
			}
			var texture = new Texture2D(w, h, TextureFormat.ARGB32, false);
			texture.SetPixels32(px);
			texture.Apply(false, false);
			return texture;
		}

		/// <summary>A packed page as a Texture2D: ARGB32 with a mip chain (what LoadImage makes of an RGBA PNG), pixels
		/// flipped to Unity's bottom-up rows, mips built, left readable as LoadImage leaves it.</summary>
		internal static Texture2D ToTexture(Kanim2Image img)
		{
			int w = img.W, h = img.H;
			var px = new Color32[w * h];
			byte[] s = img.Rgba;
			for (int y = 0; y < h; y++)
			{
				int src = (h - 1 - y) * w * 4, dst = y * w;
				for (int x = 0; x < w; x++, src += 4)
				{
					px[dst + x] = new Color32(s[src], s[src + 1], s[src + 2], s[src + 3]);
				}
			}
			var texture = new Texture2D(w, h, TextureFormat.ARGB32, true);
			texture.SetPixels32(px);
			texture.Apply(true, false);
			return texture;
		}

		// Logs every diagnostic; true when any is an error.
		private static bool Report(string tag, List<Kanim2Diagnostic> diags)
		{
			bool error = false;
			foreach (Kanim2Diagnostic d in diags)
			{
				if (d.IsError)
				{
					error = true;
					FrameworkLog.Error("KANIM2 " + tag + ": " + d);
				}
				else
				{
					FrameworkLog.Warn("KANIM2 " + tag + ": " + d);
				}
			}
			diags.Clear();
			return error;
		}
	}
}
