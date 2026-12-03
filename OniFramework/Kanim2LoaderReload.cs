using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using HarmonyLib;
using KMod;
using UnityEngine;

namespace OniFramework.Kanim2
{
	// Hot reload of kanim2 files. The swap is the LiveDev "new generation" (as in oni-livedev's KanimReloader):
	// AddKAnimMod under a unique name (ModUtil.AddKAnimMod; the same name would hit KAnimGroupFile.AddAnimMod's Replaced
	// branch, which only swaps .mod on a file already parsed), the three parse steps of a Default mod group
	// (KGlobalAnimParser), then KBatchedAnimController.SwapAnims for loaded controllers, a data write for the rest
	// and BuildingDef.AnimFiles, and Assets.AnimTable repointed.
	public static partial class Kanim2Loader
	{
		internal const float PollSeconds = 1f;
		internal const float ListSeconds = 2f;
		private const int KeepGenerations = 2;

		// One kanim2 file on disk: who scanned it, the name it holds (null while it holds none) and its stamps.
		private sealed class Watched
		{
			public Mod Mod;
			public int Order;
			public string File;
			public string Key;
			public List<string> Deps = new List<string>();
			public string Stamp;
			public string Seen;
		}

		private sealed class WatchDirEntry
		{
			public Mod Mod;
			public int Order;
			public string Dir;
		}

		// The generations of one name: [0] = what the Animation pass registered (the file or its placeholder).
		private sealed class Generations
		{
			public readonly List<KAnimFile> Files = new List<KAnimFile>();
			public int Next = 1;
		}

		private static readonly List<WatchDirEntry> watchDirs = new List<WatchDirEntry>();
		private static readonly Dictionary<string, Watched> watched = new Dictionary<string, Watched>(StringComparer.Ordinal);
		private static readonly Dictionary<string, Generations> generations = new Dictionary<string, Generations>(StringComparer.Ordinal);
		private static bool hotReload;
		private static GameObject watcher;
		private const string AnimTableField = "AnimTable";

		/// <summary>When true, a main-thread watcher polls every kanim2 file
		/// the Animation pass scanned, its <c>pages</c> and its frame <c>image</c>s once a second (and the scanned folders
		/// for new files every two seconds); a file whose stamps stay changed for two polls is re-read and swapped in as a
		/// new generation: live controllers, prefabs, <c>BuildingDef.AnimFiles</c> and <c>Assets.GetAnim</c> all get it. Only
		/// the changed file reloads: a file on a shared page leaves its group for its own until the next boot; a placeholder
		/// is replaced by the fixed file. A file that fails to reload changes nothing (the last good art stays). Default
		/// false; set it any time (a dev mod's OnLoad, or later). Dev use only: every swap walks all anim controllers.</summary>
		public static bool HotReload
		{
			get { return hotReload; }
			set
			{
				hotReload = value;
				if (value && loaded)
				{
					StartWatch();
				}
			}
		}

		/// <summary>Files swapped in by <see cref="HotReload"/> since the process started.</summary>
		public static int ReloadCount { get; private set; }

		/// <summary>Changes <see cref="HotReload"/> saw to a file holding a name that did not reload (parse, validate,
		/// page, pack or compile error); the previous generation stayed.</summary>
		public static int ReloadFailures { get; private set; }

		private static void ResetWatch()
		{
			watchDirs.Clear();
			watched.Clear();
		}

		private static void WatchDir(Mod mod, int order, string dir)
		{
			if (!watchDirs.Exists(w => string.Equals(w.Dir, dir, StringComparison.OrdinalIgnoreCase)))
			{
				watchDirs.Add(new WatchDirEntry { Mod = mod, Order = order, Dir = dir });
			}
			foreach (string file in Kanim2Files(dir))
			{
				if (!watched.ContainsKey(file))
				{
					watched[file] = new Watched { Mod = mod, Order = order, File = file };
				}
			}
		}

		private static void Own(string file, string key, Kanim2File doc)
		{
			if (file != null && watched.TryGetValue(file, out Watched w))
			{
				w.Key = key;
				w.Deps = Deps(file, doc);
			}
		}

		// The paths a file's art comes from: the file itself, its keep pages and its pack frame images.
		private static List<string> Deps(string file, Kanim2File doc)
		{
			var deps = new List<string> { file };
			if (doc == null)
			{
				return deps;
			}
			string dir = Path.GetDirectoryName(file);
			foreach (string page in doc.Pages)
			{
				if (!string.IsNullOrEmpty(page))
				{
					deps.Add(Path.GetFullPath(Path.Combine(dir, page)));
				}
			}
			foreach (Kanim2Symbol s in doc.Symbols)
			{
				foreach (Kanim2SymbolFrame f in s.Frames)
				{
					if (!string.IsNullOrEmpty(f.Image))
					{
						string p = Path.GetFullPath(Path.Combine(dir, f.Image));
						if (!deps.Contains(p))
						{
							deps.Add(p);
						}
					}
				}
			}
			return deps;
		}

		private static string StampOf(List<string> deps)
		{
			var parts = new string[deps.Count];
			for (int i = 0; i < deps.Count; i++)
			{
				var info = new FileInfo(deps[i]);
				parts[i] = info.Exists ? info.Length + ":" + info.LastWriteTimeUtc.Ticks : "-";
			}
			return string.Join("|", parts);
		}

		private static void StartWatch()
		{
			if (!hotReload || watcher != null || !loaded)
			{
				return;
			}
			foreach (Watched w in watched.Values)
			{
				w.Stamp = w.Seen = StampOf(w.Deps);
			}
			watcher = new GameObject("Kanim2HotReload");
			UnityEngine.Object.DontDestroyOnLoad(watcher);
			watcher.AddComponent<Kanim2ReloadWatcher>();
			FrameworkLog.Info("KANIM2-RELOAD watching " + watched.Count + " file(s) in " + watchDirs.Count + " folder(s)");
		}

		// One poll (Kanim2ReloadWatcher, main thread). list: also look for new files in the scanned folders.
		internal static void Poll(bool list)
		{
			if (!hotReload || adoptingClassic)
			{
				return;
			}
			if (list)
			{
				foreach (WatchDirEntry d in watchDirs)
				{
					if (!Directory.Exists(d.Dir))
					{
						continue;
					}
					foreach (string file in Kanim2Files(d.Dir))
					{
						if (!watched.ContainsKey(file))
						{
							// Stamp "" so it counts as changed; it is read once it holds still for one more poll.
							var w = new Watched { Mod = d.Mod, Order = d.Order, File = file, Stamp = "" };
							w.Deps.Add(file);
							w.Seen = StampOf(w.Deps);
							watched[file] = w;
						}
					}
				}
			}
			List<Watched> due = null;
			foreach (Watched w in watched.Values)
			{
				string now = StampOf(w.Deps);
				if (now == w.Stamp)
				{
					w.Seen = now;
					continue;
				}
				if (now != w.Seen)
				{
					w.Seen = now;
					continue;
				}
				(due ?? (due = new List<Watched>())).Add(w);
			}
			if (due == null)
			{
				return;
			}
			foreach (Watched w in due)
			{
				try
				{
					Act(w);
				}
				catch (Exception e)
				{
					if (w.Key != null)
					{
						ReloadFailures++;
					}
					FrameworkLog.Error("KANIM2-RELOAD-FAIL " + (w.Key ?? w.File) + ": " + e);
				}
				w.Stamp = w.Seen = StampOf(w.Deps);
			}
		}

		// Null when the file was swapped in, else why not (the same reason the log line gives).
        private static readonly Dictionary<string, System.Tuple<Mod, KAnimFile, string>> classicOwners = new Dictionary<string, System.Tuple<Mod, KAnimFile, string>>();
        private static readonly Dictionary<string, System.Tuple<string, KAnimFile>> studioExports = new Dictionary<string, System.Tuple<string, KAnimFile>>();
        private static bool adoptingClassic;
        private static int generationSerial;
        private static string adoptionFailure;
        private static readonly Dictionary<string, System.Action> iconRefresh = new Dictionary<string, System.Action>();

        /// <summary>Records a studio export as ownership of the current live file. Exported bytes must match it.</summary>
        public static string RecordStudioExport(string name, string root)
        {
            try { return RecordStudioExportCore(name, root); }
            catch (Exception ex) { return ex.Message; }
        }

        private static string RecordStudioExportCore(string name, string root)
        {
            if (string.IsNullOrEmpty(name) || Path.GetFileName(name) != name || name == "." || name == "..") return "invalid kanim name";
            string key = name + "_kanim";
            if (!Assets.TryGetAnim(new HashedString(key), out KAnimFile active) || active?.mod == null)
                return "no live mod generation to export";
            string folder = Path.Combine(root, "anim", "assets", name);
            if (!File.ReadAllBytes(Path.Combine(folder, name + "_build.bytes")).SequenceEqual(active.mod.build) ||
                !File.ReadAllBytes(Path.Combine(folder, name + "_anim.bytes")).SequenceEqual(active.mod.anim))
                return "exported bytes differ from the live generation; save and export again";
            studioExports[key] = System.Tuple.Create(Path.GetFullPath(root), active);
            return null;
        }

        /// <summary>Adopts a proven studio classic chain. The caller suspends saving and reloading; null means committed.
        /// The staged directory contains a compiled, roundtrip-checked document and pages. Files and live references
        /// are restored on failure; a backup of the shipped classic directory is retained on success. The suspended
        /// predecessor list receives any parsed failed-swap file so the caller retains its references/textures.</summary>
        public static string AdoptClassic(string name, string root, string stage, List<KAnimFile> predecessors, System.Action refresh)
        {
            if (adoptingClassic) return "another conversion is running";
            adoptingClassic = true;
            try { return AdoptClassicCore(name, root, stage, predecessors, refresh); }
            catch (Exception ex) { return ex.Message; }
            finally { adoptingClassic = false; }
        }

        private static string AdoptClassicCore(string name, string root, string stage, List<KAnimFile> predecessors, System.Action refresh)
        {
            if (string.IsNullOrEmpty(name) || Path.GetFileName(name) != name || name == "." || name == "..") return "invalid kanim name";
            if (!loaded) return "the Animation pass has not run yet";
            string key = name + "_kanim";
            root = Path.GetFullPath(root);
            Mod owner = Global.Instance.modManager.mods.FirstOrDefault(m => string.Equals(Path.GetFullPath(m.ContentPath), root, StringComparison.OrdinalIgnoreCase));
            bool chain = predecessors != null && predecessors.Count > 0;
            bool live = Assets.TryGetAnim(new HashedString(key), out KAnimFile active) && chain && predecessors.Contains(active);
            bool exported = studioExports.TryGetValue(key, out var export) && export.Item1 == root && chain && predecessors.Contains(export.Item2);
            bool original = classicOwners.TryGetValue(key, out var boot) && boot.Item1 == owner && chain && predecessors.Contains(boot.Item2) &&
                string.Equals(boot.Item3, Path.Combine(root, "anim", "assets", name), StringComparison.OrdinalIgnoreCase);
            bool claimant = SourceFile(key) != null || watched.Values.Any(w => w.Key == key);
            // Include unowned/new documents too: a competing source may not yet have won a watcher poll.
            if (!claimant && owner != null)
                foreach (Mod m in Global.Instance.modManager.mods.Where(m => Directory.Exists(Path.Combine(m.ContentPath, Folder))))
                    foreach (string candidate in Kanim2Files(Path.Combine(m.ContentPath, Folder)))
                    {
                        Candidate other = Read(m, 0, candidate, out Failed ignored);
                        if (other?.Key == key) claimant = true;
                    }
            string refusal = Kanim2Adoption.Refusal(owner != null, chain, live, original, exported, claimant,
                owner == null ? 0 : ClassicKeys(owner).Count(k => k == key), chain && predecessors.Any(f => f == null || f.mod == null));
            if (refusal != null) return refusal;
            string classic = Path.Combine(root, "anim", "assets", name);
            if (!Directory.Exists(classic)) return "shipped classic folder missing";
            string target = Path.Combine(root, Folder, name);
            if (Directory.Exists(target)) return "KANIM2 target already exists";
            string backup = Path.Combine(root, "livedev-bak", name + ".classic-" + Guid.NewGuid().ToString("N"));
            var w = new Watched { Mod = owner, File = Path.Combine(target, name + ".kanim2.yaml") };
            if (generations.ContainsKey(key)) return "a framework generation already exists";
            Candidate c = Read(owner, 0, Path.Combine(stage, name + ".kanim2.yaml"), out Failed bad);
            if (c == null || c.Key != key || c.Doc.Override) return "staged KANIM2 validation failed (same-owner conversion requires no override)";
            KAnimFile.Mod mod = BuildMod(c, null, key);
            if (mod == null) return "staged KANIM2 compilation failed";
            if (!mod.build.SequenceEqual(active.mod.build) || !mod.anim.SequenceEqual(active.mod.anim))
            {
                foreach (Texture2D t in mod.textures) if (t != null && !sharedTextures.Contains(t)) UnityEngine.Object.Destroy(t);
                return "staged KANIM2 differs from the live generation";
            }
            c.File = w.File; c.Dir = target;
            bool attempted = false;
            string result = Kanim2Adoption.Run(classic, backup, stage, target, () =>
            {
                var g = new Generations(); g.Files.AddRange(predecessors); generations[key] = g;
                w.Deps = Deps(w.File, c.Doc); w.Stamp = w.Seen = StampOf(w.Deps);
                adoptionFailure = null;
                attempted = true;
                if (!NewGeneration(c, mod, false, key, Stopwatch.StartNew(), true, refresh))
                    return adoptionFailure ?? "adoption parse failed; previous generation retained (see KANIM2 log)";
                w.Key = key;
                watched[w.File] = w;
                iconRefresh[key] = refresh;
                studioExports.Remove(key);
                return null;
            });
            if (result != null)
            {
                // A rollback controller may itself throw. Give the suspended LiveDev chain every parsed file,
                // so its next classic reload/revert can also find those references; never destroy their pages.
                if (generations.TryGetValue(key, out Generations failed))
                    foreach (KAnimFile f in failed.Files) if (!predecessors.Contains(f)) predecessors.Add(f);
                if (predecessors[predecessors.Count - 1] != active) predecessors.Add(active); // LiveDev's active stays last
                generations.Remove(key);
                if (!attempted)
                    foreach (Texture2D t in mod.textures) if (t != null && !sharedTextures.Contains(t)) UnityEngine.Object.Destroy(t);
            }
            return result;
        }

		private static string Act(Watched w)
		{
			if (!File.Exists(w.File))
			{
				FrameworkLog.Warn("KANIM2-RELOAD-GONE " + w.File + (w.Key != null ? ": " + w.Key + " keeps its last generation" : ""));
				return "the file is gone";
			}
			var sw = Stopwatch.StartNew();
			Candidate c = Read(w.Mod, w.Order, w.File, out Failed bad);
			if (c == null)
			{
				if (bad == null)
				{
					// requires_dlc / forbid_dlc: nothing to load in this game.
					return "requires_dlc / forbid_dlc leave nothing to load in this game";
				}
				w.Deps = Deps(w.File, bad.Doc);
				if (w.Key != null)
				{
					ReloadFailures++;
					FrameworkLog.Error("KANIM2-RELOAD-FAIL " + w.Key + " (" + w.File + "): the file has errors; the previous generation stays");
				}
				return "the file has errors (see the KANIM2 log lines); the previous generation stays";
			}
			w.Deps = Deps(w.File, c.Doc);
			string tag = c.Key + " (" + c.Mod.title + ", " + c.File + ")";
			bool born = false;
			if (w.Key != c.Key)
			{
				bool held = Assets.TryGetAnim(new HashedString(c.Key), out KAnimFile _) ||
					watched.Values.Any(o => o != w && o.Key == c.Key);
				if (held)
				{
					FrameworkLog.Warn("KANIM2-RELOAD-SKIP " + tag + ": the name is held by another file or kanim; the boot's name rules are not re-run live");
					return "the name " + c.Key + " is held by another file or kanim";
				}
				born = true;
			}
			KAnimFile.Mod mod = BuildMod(c, null, tag);
			if (mod == null)
			{
				if (!born)
				{
					ReloadFailures++;
					FrameworkLog.Error("KANIM2-RELOAD-FAIL " + tag + ": the previous generation stays");
				}
				return "the file did not build (see the KANIM2 log lines); the previous generation stays";
			}
			if (!NewGeneration(c, mod, born, tag, sw))
			{
				if (!born)
				{
					ReloadFailures++;
				}
				return "the new generation did not parse (see KANIM2-RELOAD-FAIL); the previous generation stays";
			}
			w.Key = c.Key;
			return null;
		}

		/// <summary>The kanim2 file that holds <paramref name="kanimName"/> (the KAnimFile name, with or
		/// without <c>_kanim</c>; a reload generation's <c>_k2r</c> suffix is ignored), as a full path; null when no
		/// kanim2 file the Animation pass or a reload read holds it (a classic kanim, or not loaded). For an editor that
		/// must save the source text instead of .bytes.</summary>
		public static string SourceFile(string kanimName)
		{
			if (string.IsNullOrEmpty(kanimName))
			{
				return null;
			}
			string key = kanimName;
			int r = key.LastIndexOf("_k2r", StringComparison.Ordinal);
			if (r > 0 && key.Length > r + 4 && key.Substring(r + 4).All(char.IsDigit))
			{
				key = key.Substring(0, r);
			}
			if (!key.EndsWith("_kanim", StringComparison.Ordinal))
			{
				key += "_kanim";
			}
			Watched w = watched.Values.FirstOrDefault(x => x.Key == key);
			return w != null ? Path.GetFullPath(w.File) : null;
		}

		/// <summary>For paint on a page of an <c>atlas: pack</c>
		/// kanim2 file, where frame <paramref name="frameIndex"/> of the symbol with hash <paramref name="symbolHash"/>
		/// (KAnim.Build.Symbol.hash) of kanim <paramref name="kanimName"/> comes from: <paramref name="file"/> is the full
		/// path of its frame image, <paramref name="rect"/> = [x, y, w, h], top-down px in that image, the region placed on
		/// the page (Library Kanim2Pack.FrameSource), so the symbol frame's uv rect on the page is that region texel for
		/// texel. Reads the file as it is on disk now. False with <paramref name="why"/> otherwise.</summary>
		public static bool PackFrameSource(string kanimName, int symbolHash, int frameIndex, out string file, out int[] rect, out string why)
		{
			file = null;
			rect = null;
			string path = SourceFile(kanimName);
			if (path == null)
			{
				why = "no kanim2 file holds " + kanimName;
				return false;
			}
			string text;
			try
			{
				text = File.ReadAllText(path);
			}
			catch (Exception ex)
			{
				why = "cannot read " + path + ": " + ex.Message;
				return false;
			}
			var diags = new List<Kanim2Diagnostic>();
			Kanim2File doc = Kanim2Schema.Parse(text, diags);
			if (doc == null)
			{
				why = "cannot parse " + path + ": " + (diags.Count > 0 ? diags[0].Message : "unknown");
				return false;
			}
			string dir = Path.GetDirectoryName(path);
			why = Kanim2Pack.FrameSource(doc, symbolHash, frameIndex, rel => DecodeCpu(Path.Combine(dir, rel)), out string image, out rect);
			if (why != null)
			{
				why = path + ": " + why;
				return false;
			}
			file = Path.GetFullPath(Path.Combine(dir, image));
			return true;
		}

		/// <summary>A PNG as RGBA rows top-down, always on the CPU (Decode hands GPU-measure sources to the pending pack
		/// instead, with no pixels). Null when missing or refused.</summary>
		private static Kanim2Image DecodeCpu(string path)
		{
			if (!File.Exists(path))
			{
				return null;
			}
			var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
			try
			{
				if (!ModSprites.LoadImage(texture, File.ReadAllBytes(path)))
				{
					return null;
				}
				int w = texture.width, h = texture.height;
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
				return new Kanim2Image(w, h, rgba);
			}
			finally
			{
				UnityEngine.Object.Destroy(texture);
			}
		}

		/// <summary>Reloads one kanim2 file now, on the calling
		/// (main) thread, the way <see cref="HotReload"/> does after a change: a new generation swapped into live
		/// controllers, prefabs, <c>BuildingDef.AnimFiles</c> and <c>Assets.GetAnim</c>. For an editor that has just saved
		/// the file and must show the result before the next frame. Works with <see cref="HotReload"/> off; with it on, the
		/// watcher does not reload the same save a second time. <paramref name="path"/> is a file the Animation pass scanned
		/// or a new one in a scanned folder. True when swapped in; false with <paramref name="why"/> otherwise (the
		/// previous generation stays). Counts in <see cref="ReloadCount"/> / <see cref="ReloadFailures"/>.</summary>
		public static bool ReloadNow(string path, out string why)
		{
			why = null;
            if (adoptingClassic) { why = "KANIM2 conversion in progress"; return false; }
			if (!loaded)
			{
				why = "the Animation pass has not run yet";
				return false;
			}
			if (string.IsNullOrEmpty(path))
			{
				why = "no path";
				return false;
			}
			string full = Path.GetFullPath(path);
			Watched w = watched.Values.FirstOrDefault(x => string.Equals(Path.GetFullPath(x.File), full, StringComparison.OrdinalIgnoreCase));
			if (w == null)
			{
				// A new file below a scanned folder (Kanim2Files looks in subfolders too), named as the watcher lists it.
				string file = null;
				WatchDirEntry d = null;
				foreach (WatchDirEntry x in watchDirs)
				{
					string root = Path.GetFullPath(x.Dir).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
					if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && Directory.Exists(x.Dir))
					{
						file = Kanim2Files(x.Dir).FirstOrDefault(f => string.Equals(Path.GetFullPath(f), full, StringComparison.OrdinalIgnoreCase));
						if (file != null)
						{
							d = x;
							break;
						}
					}
				}
				if (d == null)
				{
					why = "not a kanim2 file in a folder the Animation pass scanned: " + full;
					return false;
				}
				w = new Watched { Mod = d.Mod, Order = d.Order, File = file };
				w.Deps.Add(file);
				watched[file] = w;
			}
			try
			{
				why = Act(w);
			}
			catch (Exception e)
			{
				if (w.Key != null)
				{
					ReloadFailures++;
				}
				FrameworkLog.Error("KANIM2-RELOAD-FAIL " + (w.Key ?? w.File) + ": " + e);
				why = e.GetType().Name + ": " + e.Message;
			}
			w.Stamp = w.Seen = StampOf(w.Deps);
			return why == null;
		}

		private static bool NewGeneration(Candidate c, KAnimFile.Mod mod, bool born, string tag, Stopwatch sw, bool adopting = false, System.Action refresh = null)
		{
			string key = c.Key;
			if (!generations.TryGetValue(key, out Generations g))
			{
				g = new Generations();
				if (!born && Assets.TryGetAnim(new HashedString(key), out KAnimFile boot) && boot != null)
				{
					g.Files.Add(boot);
				}
				generations[key] = g;
			}
			KAnimFile old = g.Files.Count > 0 ? g.Files[g.Files.Count - 1] : null;
			string fileName = key + "_k2r" + (++generationSerial);
			KAnimFile next;
			KAnimFileData nextData;
			try
			{
				next = ModUtil.AddKAnimMod(fileName, mod);
				KAnimGroupFile.Group group = KAnimGroupFile.GetGroup(new HashedString(fileName));
				if (group == null || !group.animFiles.Contains(next))
				{
					throw new Exception("AddKAnimMod did not register group " + fileName);
				}
				KBatchGroupData data = KAnimBatchManager.Instance().GetBatchGroupData(group.id);
				var hash = new HashedString(fileName);
				HashCache.Get().Add(hash.HashValue, fileName);
				nextData = KGlobalAnimParser.Get().GetFile(next);
				nextData.maxVisSymbolFrames = 0;
				nextData.batchTag = group.id;
				nextData.buildIndex = KGlobalAnimParser.ParseBuildData(data, hash, new FastReader(mod.build), next.textureList);
				if (nextData.buildIndex < 0)
				{
					throw new Exception("the build bytes were rejected by the parser");
				}
				KGlobalAnimParser.ParseAnimData(data, hash, new FastReader(mod.anim), nextData);
				KGlobalAnimParser.PostParse(data);
				next.FinalizeLoading();
				if (nextData.build == null || nextData.animCount == 0)
				{
					throw new Exception("the parsed generation has no build or no anims");
				}
			}
			catch (Exception e)
			{
				foreach (Texture2D t in mod.textures)
				{
					if (t != null && !sharedTextures.Contains(t))
					{
						UnityEngine.Object.Destroy(t);
					}
				}
				FrameworkLog.Error("KANIM2-RELOAD-FAIL " + tag + ": parse failed, the previous generation stays: " + e.Message);
				return false;
			}
			g.Next++;
			string firstAnim = nextData.GetAnim(0).name;
			// The new generation's bindings are known before SwapAnims re-runs LoadAnims below.
			Kanim2Params.AddFile(fileName, c.Doc);

			var predecessors = new HashSet<KAnimFile>(g.Files);
            var restore = new List<System.Action>();
            if (adopting) g.Files.Add(next);
            bool Rollback(string why)
            {
                string partial = "";
                foreach (System.Action undo in restore.AsEnumerable().Reverse())
                    try { undo(); } catch (Exception error) { partial += "; rollback swap failed: " + error.Message; }
                string tableError = SetAnimTable(key, old);
                if (tableError != null) partial += "; " + tableError;
                try { refresh?.Invoke(); } catch (Exception error) { partial += "; rollback icons: " + error.Message; }
                adoptionFailure = why + (partial.Length == 0 ? "; previous generation restored" : "; partial rollback" + partial);
                FrameworkLog.Error("KANIM2 adoption: " + adoptionFailure);
                return false;
            }
            int swapped = 0, written = 0, redirected = 0, failed = 0, defs = 0;
            try
            {
			if (old != null)
			{
				foreach (KBatchedAnimController k in UnityEngine.Object.FindObjectsByType<KBatchedAnimController>(FindObjectsInactive.Include, FindObjectsSortMode.None))
				{
					KAnimFile[] files = k.AnimFiles;
					if (files == null || !files.Any(predecessors.Contains))
					{
						continue;
					}
					if (adopting)
                    {
                        string bank = k.CurrentAnim?.name; KAnim.PlayMode mode = k.GetMode();
                        restore.Add(() => {
                            if (k.batchGroupID.IsValid) { k.SwapAnims(files); if (bank != null) k.Play(bank, mode); }
                            else k.AnimFiles = files;
                        });
                    }
                    KAnimFile[] repl = files.Select(f => predecessors.Contains(f) ? next : f).ToArray();
					try
					{
						if (!k.batchGroupID.IsValid)
						{
							k.AnimFiles = repl;
							written++;
							continue;
						}
						string before = k.CurrentAnim?.name;
						KAnim.PlayMode mode = k.GetMode();
						k.SwapAnims(repl);
						swapped++;
						if (before != null && k.CurrentAnim == null)
						{
							k.Play(firstAnim, mode);
							redirected++;
						}
					}
					catch (Exception e)
					{
						failed++;
						FrameworkLog.Warn("KANIM2-RELOAD " + key + ": " + k.name + " swap threw " + e.GetType().Name + ": " + e.Message);
					}
				}
				foreach (BuildingDef def in Assets.BuildingDefs)
				{
					if (def?.AnimFiles == null)
					{
						continue;
					}
					for (int i = 0; i < def.AnimFiles.Length; i++)
					{
						if (predecessors.Contains(def.AnimFiles[i]))
						{
							if (adopting) { int slot = i; KAnimFile prior = def.AnimFiles[i]; restore.Add(() => def.AnimFiles[slot] = prior); }
                            def.AnimFiles[i] = next;
							defs++;
						}
					}
				}
			}
			string table = SetAnimTable(key, next);
            try
            {
                if (adopting && (failed > 0 || table != null)) throw new Exception("partial controller swap or Assets table unavailable");
                if (refresh != null) refresh();
                else if (iconRefresh.TryGetValue(key, out System.Action redraw)) redraw?.Invoke();
            }
            catch (Exception ex)
            {
                if (!adopting) { FrameworkLog.Warn("KANIM2 icons: " + ex.Message); }
                else
                {
                    return Rollback(ex.Message);
                }
            }
			foreach (Kanim2Anim a in c.Doc.Anims)
			{
				if (a.Drive == "sim")
				{
					AnimDrive.AddAnim(fileName, a.Name);
				}
			}
			if (!adopting) g.Files.Add(next);
			int freed = adopting ? 0 : FreeOld(g);
			bool wasPlaceholder = placeholderNames.Remove(key);
			if (wasPlaceholder)
			{
				PlaceholderCount--;
			}
			ReloadCount++;
			FrameworkLog.Info("KANIM2-RELOAD " + tag + " gen " + (g.Next - 1) + " as " + fileName + (born ? " (born)" : "") +
				(wasPlaceholder ? " (replaces the placeholder)" : "") + ": " + mod.textures.Count + " page(s), swapped " + swapped +
				" written " + written + " redirected " + redirected + " failed " + failed + " defs " + defs + " freed " + freed +
				" ms " + sw.Elapsed.TotalMilliseconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) +
				(table != null ? "; " + table : ""));
			return true;
            }
            catch (Exception ex)
            {
                if (!adopting) throw;
                return Rollback(ex.Message);
            }
		}

		// Assets.AnimTable is private: the one reflection write, so Assets.GetAnim gives the new file.
		private static string SetAnimTable(string key, KAnimFile file)
		{
			if (AccessTools.Field(typeof(Assets), AnimTableField)?.GetValue(null) is Dictionary<HashedString, KAnimFile> table)
			{
				table[new HashedString(key)] = file;
				return null;
			}
			return "Assets." + AnimTableField + " not found as Dictionary<HashedString, KAnimFile>; new spawns get the old art";
		}

		// Destroys the page textures of generations older than the last KeepGenerations; never generation 0's (the
		// boot file or placeholder) and never a shared page.
		private static int FreeOld(Generations g)
		{
			int freed = 0;
            var referenced = new HashSet<KAnimFile>();
            foreach (var k in UnityEngine.Object.FindObjectsByType<KBatchedAnimController>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                if (k.AnimFiles != null) referenced.UnionWith(k.AnimFiles);
            foreach (var d in Assets.BuildingDefs)
                if (d?.AnimFiles != null) referenced.UnionWith(d.AnimFiles);
            for (int i = 1; i < g.Files.Count - KeepGenerations; i++)
			{
				KAnimFile f = g.Files[i];
				if (referenced.Contains(f) || f?.mod?.textures == null)
				{
					continue;
				}
				foreach (Texture2D t in f.mod.textures)
				{
					if (t != null && !sharedTextures.Contains(t))
					{
						UnityEngine.Object.Destroy(t);
						freed++;
					}
				}
				f.mod.textures.Clear();
			}
			return freed;
		}
	}

	/// <summary>The <see cref="Kanim2Loader.HotReload"/> poll: Update runs in the menu and in a paused game.</summary>
	internal sealed class Kanim2ReloadWatcher : MonoBehaviour
	{
		private float nextPoll, nextList;

		private void Update()
		{
			float now = Time.unscaledTime;
			if (now < nextPoll)
			{
				return;
			}
			nextPoll = now + Kanim2Loader.PollSeconds;
			bool list = now >= nextList;
			if (list)
			{
				nextList = now + Kanim2Loader.ListSeconds;
			}
			Kanim2Loader.Poll(list);
		}
	}
}
