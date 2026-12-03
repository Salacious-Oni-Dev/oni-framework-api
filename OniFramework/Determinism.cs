using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// The instrument for a determinism mode. Today this is the digest alone: there is no mode
	/// yet to switch on, and the test lands before any fix, so every later slice reports its progress as "the first frame
	/// two runs disagree on" moving later.
	///
	/// <b>Credit.</b> The list of non-determinism sources this digest is built to see comes from
	/// the research of GitHub user <b>alexxmirny</b>'s <i>Determinism</i> mod
	/// (<c>github.com/alexxmirny/oni_mods</c>, <c>determinism/</c>). That repository carries no
	/// license, so none of its code is used here; this is our own implementation.
	///
	/// <b>SELF-CONTAINED ON PURPOSE.</b> Nothing in this file references another OniFramework
	/// type, and its two custom-SimDLL reads are its own P/Invokes. The deterministic multiplayer
	/// project builds on the frozen vanilla sim and needs the same digest, so this file has to be
	/// liftable into an assembly of its own unchanged.
	/// </summary>
	public static class Determinism
	{
		/// <summary>
		/// One CSV row per 200 ms sim frame: an FNV-style hash of each piece of game state that
		/// two runs of the same save should agree on, so a compare
		/// can name the first frame and the first
		/// column where two runs part.
		///
		/// <b>When a row is taken.</b> In a postfix on <c>Game.UnsafeSim200ms</c>, only when it
		/// was called with a real step (<c>dt &gt; 0</c>): <c>Game.SimEveryTick</c> calls it with
		/// <c>0.2f</c> on one sub-tick in twelve and with <c>0f</c> on every render frame that
		/// produced none. At that point <c>Grid.*</c> holds the
		/// frame <c>StepTheSim</c> has just bound, and the game has applied its solid and liquid
		/// changes. The 0-dt calls are deliberately not rows: how many there are follows the
		/// frame rate, which is itself one of the sources being measured.
		///
		/// <b>Row 0</b> is the loaded state, taken by <see cref="Arm"/> before the first frame is
		/// sent. Two runs of one save that already disagree there disagree about the load, not
		/// about the simulation.
		///
		/// <b>Stock and custom SimDLL.</b> Every column except two reads state a stock game
		/// publishes: the grid arrays the game's own SimDLL fills, and managed objects. The two
		/// others, <c>rng_sim</c> and <c>ext_cells</c>, read through exports only the custom
		/// SimDLL has; on a stock one, or with <see cref="ReadCustomSim"/> off, they are written
		/// as <c>n/a</c> and the compare tool skips them.
		///
		/// <b>Order.</b> Every collection is visited in an order that comes from the save
		/// (<c>KPrefabID.InstanceID</c>, which is serialized, or a network's index), never in the
		/// iteration order of a hash container: Mono's address-based <c>GetHashCode</c> would make
		/// the digest itself differ between two processes.
		///
		/// <b>Cost.</b> Opt-in only. The <c>digest_us</c> column records what each row cost; it is
		/// not compared. Each column's own cost is in the <c>.diag.csv</c> sidecar.
		/// </summary>
		public static class Digest
		{
			/// <summary>The CSV format this writes. Bump it when a column is added, removed or
			/// changes meaning, so a compare of two files can refuse a mismatch.</summary>
			public const int FormatVersion = 2;

			/// <summary>
			/// Every column, in file order. <c>frame</c> is the key; <c>gametime_bits</c> is the
			/// game clock as the exact bits of its float, which two clients that joined a session
			/// at different times still share; <c>gametime</c> is the same value readable, and
			/// <c>digest_us</c> is the row's cost. <c>rng_util</c> and <c>rng_germ</c> are the two
			/// <c>KRandom</c> streams a running colony holds (<c>Util.random</c> and
			/// <c>GermExposureTracker</c>'s). All others are 16 hex digits of hash, or
			/// <c>n/a</c>, or <c>err:Type</c> when reading that column threw.
			/// </summary>
			public static readonly string[] Columns =
			{
				"frame", "gametime_bits", "gametime",
				"cells_element", "cells_mass", "cells_temp", "cells_radiation",
				"cells_disease_idx", "cells_disease_count",
				"dupe_pos", "dupe_state", "storage", "logic", "power",
				"rng_unity", "rng_util", "rng_germ", "rng_sim", "ext_cells",
				"digest_us",
			};

			private static bool installed;
			private static StreamWriter writer;
			private static string path;
			private static string label;
			private static long rows;
			private static bool armed;
			private static System.Action onFirstFrame;
			private static readonly StringBuilder line = new StringBuilder(512);
			private static readonly HashSet<string> warned = new HashSet<string>();

			// The DIAGNOSTIC SIDECARS, written beside the digest and never compared. The digest
			// says WHERE two runs part; these say why a row cost what it did and what the game did
			// between two rows:
			//   <file>.diag.csv   one line per row: the dt of the call that wrote it, how many
			//                     0-dt calls and render frames ran since the previous row, the
			//                     wall clock between them, and each column's own cost;
			//   <file>.dupes.csv  the raw values dupe_pos and dupe_state hash, one line per
			//                     duplicant, for the first DupeDetailRows rows only.
			// Plain files, not columns, so the digest format and det-compare do not change.
			private const int DupeDetailRows = 120;
			private static StreamWriter diag;
			private static StreamWriter dupes;
			private static readonly StringBuilder diagLine = new StringBuilder(256);
			private static float rowDt;
			private static int zeroDtCalls;
			private static int lastFrameCount;
			private static long lastRowTicks;

			/// <summary>Whether <see cref="Install"/> has run.</summary>
			public static bool Installed
			{
				get { return installed; }
			}

			/// <summary>Whether a digest file is open and taking rows.</summary>
			public static bool Running
			{
				get { return writer != null; }
			}

			/// <summary>Whether <see cref="Arm"/> is waiting for the first frame.</summary>
			public static bool Armed
			{
				get { return armed; }
			}

			/// <summary>The file being written, or the last one written.</summary>
			public static string Path
			{
				get { return path; }
			}

			/// <summary>Rows written to the current file, row 0 included.</summary>
			public static long Rows
			{
				get { return rows; }
			}

			/// <summary>
			/// Whether to read the two custom-SimDLL columns. Both go through an export that waits
			/// for the sim's worker thread before it reads, so on the custom SimDLL a row with
			/// them on also fixes when that wait happens. That is an observer effect on exactly
			/// the hand-off timing being measured; a run that wants to rule it out turns
			/// this off. Default on.
			/// </summary>
			public static bool ReadCustomSim { get; set; } = true;

			/// <summary>
			/// Whether the custom SimDLL's exports answered. Null until a row has tried; false on
			/// a stock SimDLL.
			/// </summary>
			public static bool? CustomSimPresent
			{
				get { return customSim; }
			}

			/// <summary>
			/// Wires the two Harmony patches on <c>Game.UnsafeSim200ms</c>. OniFramework patches
			/// nothing by being loaded, so a consumer calls this from its <c>UserMod2.OnLoad</c>.
			/// Both patches return at once when no digest is armed or running.
			/// </summary>
			public static void Install(Harmony harmony)
			{
				if (harmony == null)
				{
					throw new ArgumentNullException("harmony");
				}
				if (installed)
				{
					return;
				}
				MethodInfo target = AccessTools.Method(typeof(Game), "UnsafeSim200ms",
					new Type[] { typeof(float) });
				if (target == null)
				{
					throw new InvalidOperationException(
						"Determinism.Digest.Install could not find Game.UnsafeSim200ms(float). The "
						+ "game build has moved and the digest would silently never write a row, so "
						+ "this throws instead. Re-check the member against the current game build.");
				}
				// Declared in the patch table.
				if (!PatchTable.Declare(harmony.Id, typeof(Game), "UnsafeSim200ms", new[] { typeof(float) },
						PatchKind.Prefix, typeof(Digest), "UnsafeSim200msPrefix")
					|| !PatchTable.Declare(harmony.Id, typeof(Game), "UnsafeSim200ms", new[] { typeof(float) },
						PatchKind.Postfix, typeof(Digest), "UnsafeSim200msPostfix"))
				{
					throw new InvalidOperationException(
						"Determinism.Digest.Install could not patch Game.UnsafeSim200ms(float) (see the "
						+ "patch table's MISSING line); the digest would silently never write a row.");
				}
				installed = true;
			}

			/// <summary>
			/// Opens <paramref name="file"/> and writes row 0, the current state, now. Use this in
			/// a world that is already running; a run that must start from the loaded state uses
			/// <see cref="Arm"/>. Returns false, and logs why, if the file cannot be opened or a
			/// digest is already running.
			/// </summary>
			public static bool Start(string file, string runLabel = null)
			{
				if (!Open(file, runLabel))
				{
					return false;
				}
				WriteRow();
				return true;
			}

			/// <summary>
			/// Opens <paramref name="file"/> now, and on the first <c>Game.UnsafeSim200ms</c> call
			/// after it (whatever its <c>dt</c>), before that call sends its frame to the sim:
			/// invokes <paramref name="firstFrame"/>, then writes row 0. Arm from <c>OnLoad</c> or
			/// before a load and row 0 is the loaded world, before a single frame has run.
			///
			/// <paramref name="firstFrame"/> is where a run pins whatever it pins. A message it
			/// queues there (the custom SimDLL's random state, say) is sent before the first
			/// <c>NewGameFrame</c>, so it is in force for frame 1.
			/// </summary>
			public static bool Arm(string file, string runLabel = null, System.Action firstFrame = null)
			{
				if (!Open(file, runLabel))
				{
					return false;
				}
				onFirstFrame = firstFrame;
				armed = true;
				return true;
			}

			/// <summary>Flushes and closes the file. Safe to call when nothing is running.</summary>
			public static void Stop()
			{
				armed = false;
				onFirstFrame = null;
				if (writer == null)
				{
					return;
				}
				try
				{
					writer.Flush();
					writer.Dispose();
				}
				catch (Exception e)
				{
					Debug.LogWarning("[OniFramework] Determinism.Digest: closing " + path + ": "
						+ e.Message);
				}
				writer = null;
				CloseSidecar(ref diag);
				CloseSidecar(ref dupes);
				Debug.Log("[OniFramework] Determinism.Digest: stopped, " + rows + " row(s) in "
					+ path);
			}

			private static IEnumerable<string> ColumnCostNames()
			{
				for (int i = 3; i < Columns.Length - 1; i++)
				{
					yield return Columns[i] + "_us";
				}
			}

			// A sidecar that cannot be opened is logged and skipped: it is a diagnostic, and the
			// digest it sits beside is the measurement.
			private static StreamWriter OpenSidecar(string file, string suffix, string header)
			{
				string sidecar = System.IO.Path.ChangeExtension(file, null) + suffix;
				try
				{
					StreamWriter w = new StreamWriter(sidecar, false, new UTF8Encoding(false));
					w.Write("# oni-det-sidecar v1 label=" + label + " digest="
						+ System.IO.Path.GetFileName(file) + "\n" + header + "\n");
					return w;
				}
				catch (Exception e)
				{
					Debug.LogWarning("[OniFramework] Determinism.Digest: cannot open " + sidecar
						+ ", writing the digest without it: " + e.Message);
					return null;
				}
			}

			private static void CloseSidecar(ref StreamWriter w)
			{
				if (w == null)
				{
					return;
				}
				try
				{
					w.Flush();
					w.Dispose();
				}
				catch (Exception e)
				{
					Debug.LogWarning("[OniFramework] Determinism.Digest: closing a sidecar: "
						+ e.Message);
				}
				w = null;
			}

			private static bool Open(string file, string runLabel)
			{
				if (writer != null)
				{
					Debug.LogWarning("[OniFramework] Determinism.Digest: already writing " + path
						+ "; Stop it first");
					return false;
				}
				if (string.IsNullOrEmpty(file))
				{
					Debug.LogWarning("[OniFramework] Determinism.Digest: no file given");
					return false;
				}
				try
				{
					string dir = System.IO.Path.GetDirectoryName(file);
					if (!string.IsNullOrEmpty(dir))
					{
						Directory.CreateDirectory(dir);
					}
					writer = new StreamWriter(file, false, new UTF8Encoding(false));
				}
				catch (Exception e)
				{
					Debug.LogWarning("[OniFramework] Determinism.Digest: cannot open " + file + ": "
						+ e.Message);
					writer = null;
					return false;
				}
				path = file;
				label = string.IsNullOrEmpty(runLabel) ? "-" : runLabel.Replace(' ', '_');
				rows = 0;
				warned.Clear();
				bool custom = ReadCustomSim && ProbeCustomSim();
				writer.Write("# oni-det-digest v" + FormatVersion + " label=" + label + " sim="
					+ (custom ? "custom" : "stock") + " unity=" + Application.unityVersion
					+ " started=" + System.DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)
					+ "\n");
				writer.Write(string.Join(",", Columns) + "\n");
				writer.Flush();
				diag = OpenSidecar(file, ".diag.csv", "frame,dt,zero_dt_calls,render_frames,wall_us,"
					+ string.Join(",", ColumnCostNames()) + ",write_us");
				dupes = OpenSidecar(file, ".dupes.csv",
					"frame,instance,x,y,z,cell,chore_id,chore_type,calories,stress,hp,breath");
				rowDt = 0f;
				zeroDtCalls = 0;
				lastFrameCount = Time.frameCount;
				lastRowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
				Debug.Log("[OniFramework] Determinism.Digest: writing " + file + " (sim="
					+ (custom ? "custom" : "stock") + ")");
				return true;
			}

			// Not attributed: wired by Install() alone, so a consumer's PatchAll cannot sweep
			// them up. The parameter name matches the game's own (`dt`), which Harmony binds on.
			private static void UnsafeSim200msPrefix(float dt)
			{
				if (!armed)
				{
					return;
				}
				armed = false;
				rowDt = dt;
				System.Action first = onFirstFrame;
				onFirstFrame = null;
				if (first != null)
				{
					try
					{
						first();
					}
					catch (Exception e)
					{
						Debug.LogWarning("[OniFramework] Determinism.Digest: first-frame callback "
							+ "threw: " + e);
					}
				}
				WriteRow();
			}

			private static void UnsafeSim200msPostfix(float dt)
			{
				if (writer == null || armed)
				{
					return;
				}
				if (dt <= 0f)
				{
					zeroDtCalls++;
					return;
				}
				rowDt = dt;
				WriteRow();
			}

			// ------------------------------------------------------------------ the row

			private static void WriteRow()
			{
				long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
				line.Length = 0;
				line.Append(rows.ToString(CultureInfo.InvariantCulture));
				float time = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0f;
				line.Append(',').Append(FloatBits(time).ToString("x8", CultureInfo.InvariantCulture));
				line.Append(',').Append(time.ToString("R", CultureInfo.InvariantCulture));
				diagLine.Length = 0;
				int frameCount = Time.frameCount;
				diagLine.Append(rows.ToString(CultureInfo.InvariantCulture))
					.Append(',').Append(rowDt.ToString("R", CultureInfo.InvariantCulture))
					.Append(',').Append(zeroDtCalls.ToString(CultureInfo.InvariantCulture))
					.Append(',').Append((frameCount - lastFrameCount).ToString(CultureInfo.InvariantCulture))
					.Append(',').Append(TicksToUs(t0 - lastRowTicks).ToString(CultureInfo.InvariantCulture));
				zeroDtCalls = 0;
				lastFrameCount = frameCount;
				lastRowTicks = t0;

				Column("cells_element", CellsElement);
				Column("cells_mass", CellsMass);
				Column("cells_temp", CellsTemperature);
				Column("cells_radiation", CellsRadiation);
				Column("cells_disease_idx", CellsDiseaseIdx);
				Column("cells_disease_count", CellsDiseaseCount);
				Column("dupe_pos", DupePositions);
				Column("dupe_state", DupeState);
				Column("storage", Storages);
				Column("logic", Logic);
				Column("power", Power);
				Column("rng_unity", RngUnity);
				Column("rng_util", RngUtil);
				Column("rng_germ", RngGerm);
				Column("rng_sim", RngSim);
				Column("ext_cells", ExtCells);

				long tw = System.Diagnostics.Stopwatch.GetTimestamp();
				long us = TicksToUs(tw - t0);
				line.Append(',').Append(us.ToString(CultureInfo.InvariantCulture));
				if (rows < DupeDetailRows)
				{
					DupeDetail();
				}
				try
				{
					writer.Write(line.Append('\n').ToString());
					writer.Flush();
					if (diag != null)
					{
						diagLine.Append(',').Append(TicksToUs(
							System.Diagnostics.Stopwatch.GetTimestamp() - tw)
							.ToString(CultureInfo.InvariantCulture));
						diag.Write(diagLine.Append('\n').ToString());
						diag.Flush();
					}
				}
				catch (Exception e)
				{
					Debug.LogWarning("[OniFramework] Determinism.Digest: write failed, stopping: "
						+ e.Message);
					Stop();
					return;
				}
				rows++;
			}

			/// <summary>A column reader: returns false for n/a.</summary>
			private delegate bool Reader(ref Hash h);

			private static long TicksToUs(long ticks)
			{
				return ticks * 1000000L / System.Diagnostics.Stopwatch.Frequency;
			}

			private static void Column(string name, Reader read)
			{
				long c0 = System.Diagnostics.Stopwatch.GetTimestamp();
				try
				{
					ColumnValue(name, read);
				}
				finally
				{
					diagLine.Append(',').Append(TicksToUs(System.Diagnostics.Stopwatch.GetTimestamp()
						- c0).ToString(CultureInfo.InvariantCulture));
				}
			}

			private static void ColumnValue(string name, Reader read)
			{
				line.Append(',');
				try
				{
					Hash h = Hash.Create();
					if (read(ref h))
					{
						line.Append(h.Value.ToString("x16", CultureInfo.InvariantCulture));
					}
					else
					{
						line.Append("n/a");
					}
				}
				catch (Exception e)
				{
					line.Append("err:").Append(e.GetType().Name);
					if (warned.Add(name))
					{
						Debug.LogWarning("[OniFramework] Determinism.Digest: column " + name
							+ " threw (reported once): " + e);
					}
				}
			}

			// ------------------------------------------------------------------ cells

			private static unsafe bool CellsElement(ref Hash h)
			{
				return Grid.elementIdx != null && h.Bytes((byte*)Grid.elementIdx,
					Grid.CellCount * sizeof(ushort));
			}

			private static unsafe bool CellsMass(ref Hash h)
			{
				return Grid.mass != null && h.Bytes((byte*)Grid.mass, Grid.CellCount * sizeof(float));
			}

			private static unsafe bool CellsTemperature(ref Hash h)
			{
				return Grid.temperature != null && h.Bytes((byte*)Grid.temperature,
					Grid.CellCount * sizeof(float));
			}

			private static unsafe bool CellsRadiation(ref Hash h)
			{
				return Grid.radiation != null && h.Bytes((byte*)Grid.radiation,
					Grid.CellCount * sizeof(float));
			}

			private static unsafe bool CellsDiseaseIdx(ref Hash h)
			{
				return Grid.diseaseIdx != null && h.Bytes(Grid.diseaseIdx, Grid.CellCount);
			}

			private static unsafe bool CellsDiseaseCount(ref Hash h)
			{
				return Grid.diseaseCount != null && h.Bytes((byte*)Grid.diseaseCount,
					Grid.CellCount * sizeof(int));
			}

			// ------------------------------------------------------------------ objects

			private static readonly List<KeyValuePair<int, MinionIdentity>> minions =
				new List<KeyValuePair<int, MinionIdentity>>();

			private static void SortedMinions()
			{
				minions.Clear();
				foreach (MinionIdentity m in Components.LiveMinionIdentities.Items)
				{
					if (m == null)
					{
						continue;
					}
					KPrefabID id = m.GetComponent<KPrefabID>();
					minions.Add(new KeyValuePair<int, MinionIdentity>(
						id != null ? id.InstanceID : KPrefabID.InvalidInstanceID, m));
				}
				minions.Sort((a, b) => a.Key.CompareTo(b.Key));
			}

			private static bool DupePositions(ref Hash h)
			{
				SortedMinions();
				h.Int(minions.Count);
				foreach (KeyValuePair<int, MinionIdentity> m in minions)
				{
					Vector3 p = m.Value.transform.GetPosition();
					h.Int(m.Key);
					h.Float(p.x);
					h.Float(p.y);
					h.Float(p.z);
				}
				return true;
			}

			private static bool DupeState(ref Hash h)
			{
				SortedMinions();
				Database.Amounts amounts = Db.Get().Amounts;
				h.Int(minions.Count);
				foreach (KeyValuePair<int, MinionIdentity> m in minions)
				{
					GameObject go = m.Value.gameObject;
					h.Int(m.Key);
					h.Int(Grid.PosToCell(go));
					ChoreDriver driver = go.GetComponent<ChoreDriver>();
					Chore chore = driver != null ? driver.GetCurrentChore() : null;
					h.Int(chore != null ? chore.id : -1);
					h.Int(chore != null && chore.choreType != null ? chore.choreType.IdHash.HashValue : 0);
					AmountValue(ref h, amounts.Calories, go);
					AmountValue(ref h, amounts.Stress, go);
					AmountValue(ref h, amounts.HitPoints, go);
					AmountValue(ref h, amounts.Breath, go);
				}
				return true;
			}

			// The values DupePositions and DupeState hash, raw, so a divergence in either column can
			// be traced to one duplicant and one field. Called after the columns, so it reuses the
			// sorted list they built and cannot change what they saw.
			private static void DupeDetail()
			{
				if (dupes == null)
				{
					return;
				}
				try
				{
					Database.Amounts amounts = Db.Get().Amounts;
					string frame = rows.ToString(CultureInfo.InvariantCulture);
					foreach (KeyValuePair<int, MinionIdentity> m in minions)
					{
						if (m.Value == null)
						{
							continue;
						}
						GameObject go = m.Value.gameObject;
						Vector3 p = m.Value.transform.GetPosition();
						ChoreDriver driver = go.GetComponent<ChoreDriver>();
						Chore chore = driver != null ? driver.GetCurrentChore() : null;
						dupes.Write(frame + "," + m.Key.ToString(CultureInfo.InvariantCulture)
							+ "," + R(p.x) + "," + R(p.y) + "," + R(p.z)
							+ "," + Grid.PosToCell(go).ToString(CultureInfo.InvariantCulture)
							+ "," + (chore != null ? chore.id : -1).ToString(CultureInfo.InvariantCulture)
							+ "," + (chore != null && chore.choreType != null ? chore.choreType.Id : "-")
							+ "," + AmountText(amounts.Calories, go) + "," + AmountText(amounts.Stress, go)
							+ "," + AmountText(amounts.HitPoints, go) + "," + AmountText(amounts.Breath, go)
							+ "\n");
					}
					dupes.Flush();
				}
				catch (Exception e)
				{
					if (warned.Add("dupes.csv"))
					{
						Debug.LogWarning("[OniFramework] Determinism.Digest: dupe detail threw "
							+ "(reported once): " + e);
					}
				}
			}

			private static string R(float f)
			{
				return f.ToString("R", CultureInfo.InvariantCulture);
			}

			private static string AmountText(Klei.AI.Amount amount, GameObject go)
			{
				Klei.AI.AmountInstance a = amount != null ? amount.Lookup(go) : null;
				return a == null ? "-" : R(a.value);
			}

			private static void AmountValue(ref Hash h, Klei.AI.Amount amount, GameObject go)
			{
				Klei.AI.AmountInstance a = amount != null ? amount.Lookup(go) : null;
				if (a == null)
				{
					h.Int(0x7fc0dead);
				}
				else
				{
					h.Float(a.value);
				}
			}

			private static readonly List<KeyValuePair<int, GameObject>> holders =
				new List<KeyValuePair<int, GameObject>>();
			private static readonly HashSet<GameObject> seen = new HashSet<GameObject>();
			private static readonly List<KeyValuePair<int, GameObject>> items =
				new List<KeyValuePair<int, GameObject>>();

			private static bool Storages(ref Hash h)
			{
				holders.Clear();
				seen.Clear();
				int unkeyed = 0;
				// The HashSet only de-duplicates; nothing iterates it, so its order cannot leak.
				foreach (Storage s in UnityEngine.Object.FindObjectsByType<Storage>(FindObjectsSortMode.None))
				{
					GameObject go = s.gameObject;
					if (!seen.Add(go))
					{
						continue;
					}
					KPrefabID id = go.GetComponent<KPrefabID>();
					if (id == null)
					{
						unkeyed++;
						continue;
					}
					holders.Add(new KeyValuePair<int, GameObject>(id.InstanceID, go));
				}
				holders.Sort((a, b) => a.Key.CompareTo(b.Key));
				h.Int(holders.Count);
				h.Int(unkeyed);
				foreach (KeyValuePair<int, GameObject> holder in holders)
				{
					h.Int(holder.Key);
					// A building may carry several Storages; GetComponents returns them in the
					// prefab's component order, which is fixed.
					Storage[] storages = holder.Value.GetComponents<Storage>();
					h.Int(storages.Length);
					foreach (Storage s in storages)
					{
						items.Clear();
						foreach (GameObject item in s.items)
						{
							if (item == null)
							{
								continue;
							}
							KPrefabID iid = item.GetComponent<KPrefabID>();
							items.Add(new KeyValuePair<int, GameObject>(
								iid != null ? iid.InstanceID : KPrefabID.InvalidInstanceID, item));
						}
						items.Sort((a, b) => a.Key.CompareTo(b.Key));
						h.Int(items.Count);
						foreach (KeyValuePair<int, GameObject> it in items)
						{
							h.Int(it.Key);
							KPrefabID iid = it.Value.GetComponent<KPrefabID>();
							h.Int(iid != null ? iid.PrefabTag.GetHash() : 0);
							PrimaryElement pe = it.Value.GetComponent<PrimaryElement>();
							if (pe == null)
							{
								h.Int(0);
								continue;
							}
							h.Int((int)pe.ElementID);
							h.Float(pe.Mass);
							h.Float(pe.Temperature);
							h.Int(pe.DiseaseIdx);
							h.Int(pe.DiseaseCount);
						}
					}
				}
				return true;
			}

			private static bool Logic(ref Hash h)
			{
				if (Game.Instance == null || Game.Instance.logicCircuitSystem == null)
				{
					return false;
				}
				IList<UtilityNetwork> networks = Game.Instance.logicCircuitSystem.GetNetworks();
				h.Int(networks.Count);
				foreach (UtilityNetwork n in networks)
				{
					LogicCircuitNetwork logic = n as LogicCircuitNetwork;
					h.Int(n.id);
					h.Int(logic != null ? logic.OutputValue : int.MinValue);
				}
				return true;
			}

			private static readonly List<KeyValuePair<int, float>> stores =
				new List<KeyValuePair<int, float>>();

			private static bool Power(ref Hash h)
			{
				if (Game.Instance == null || Game.Instance.electricalConduitSystem == null
					|| Game.Instance.circuitManager == null)
				{
					return false;
				}
				CircuitManager circuits = Game.Instance.circuitManager;
				IList<UtilityNetwork> networks = Game.Instance.electricalConduitSystem.GetNetworks();
				h.Int(networks.Count);
				foreach (UtilityNetwork n in networks)
				{
					ushort id = (ushort)n.id;
					h.Int(n.id);
					h.Float(circuits.GetWattsUsedByCircuit(id));
					h.Float(circuits.GetJoulesAvailableOnCircuit(id));
				}
				stores.Clear();
				foreach (Battery b in Components.Batteries.Items)
				{
					if (b != null)
					{
						stores.Add(new KeyValuePair<int, float>(InstanceId(b), b.JoulesAvailable));
					}
				}
				HashStores(ref h);
				stores.Clear();
				foreach (Generator g in Components.Generators.Items)
				{
					if (g != null)
					{
						stores.Add(new KeyValuePair<int, float>(InstanceId(g), g.JoulesAvailable));
					}
				}
				HashStores(ref h);
				return true;
			}

			private static void HashStores(ref Hash h)
			{
				stores.Sort((a, b) => a.Key.CompareTo(b.Key));
				h.Int(stores.Count);
				foreach (KeyValuePair<int, float> s in stores)
				{
					h.Int(s.Key);
					h.Float(s.Value);
				}
			}

			private static int InstanceId(Component c)
			{
				KPrefabID id = c.GetComponent<KPrefabID>();
				return id != null ? id.InstanceID : KPrefabID.InvalidInstanceID;
			}

			// ------------------------------------------------------------------ random streams

			private static unsafe bool RngUnity(ref Hash h)
			{
				UnityEngine.Random.State state = UnityEngine.Random.state;
				return h.Bytes((byte*)&state, sizeof(UnityEngine.Random.State));
			}

			// Every KRandom the game holds past one call (every `KRandom` and `SeededRandom` site in
			// Assembly-CSharp and -firstpass). Two live in a running colony and both are columns:
			//   * Util.random: private static, seeded from Environment.TickCount,
			// so it differs on every load -> rng_util;
			//   * GermExposureTracker.rng: a SeededRandom seeded with
			//     the cycle number at spawn, advanced by every infection it picks -> rng_germ.
			// The rest are not state: worldgen and POI/geyser configurators build a KRandom from the
			// world seed and drop it, ColonyDestinationSelectScreen's lives in the front end, and
			// three draw from a fresh TickCount-seeded KRandom inside one call.
			// Those
			// three are non-determinism no column can read; it shows only through what they choose
			// (a printing-pod candidate's traits, orbital decoration), which this digest does not
			// hash.
			private static FieldInfo utilRandom;
			private static FieldInfo kInext, kInextp, kSeeds;
			private static FieldInfo germRng, germAccumulation, seededRnd;
			private static bool rngResolved;

			private static void ResolveRng()
			{
				if (rngResolved)
				{
					return;
				}
				rngResolved = true;
				utilRandom = AccessTools.Field(typeof(global::Util), "random");
				kInext = AccessTools.Field(typeof(KRandom), "inext");
				kInextp = AccessTools.Field(typeof(KRandom), "inextp");
				kSeeds = AccessTools.Field(typeof(KRandom), "SeedArray");
				germRng = AccessTools.Field(typeof(GermExposureTracker), "rng");
				germAccumulation = AccessTools.Field(typeof(GermExposureTracker), "accumulation");
				seededRnd = AccessTools.Field(typeof(SeededRandom), "rnd");
			}

			private static bool KRandomState(object rng, ref Hash h)
			{
				if (rng == null || kInext == null || kInextp == null || kSeeds == null)
				{
					return false;
				}
				h.Int((int)kInext.GetValue(rng));
				h.Int((int)kInextp.GetValue(rng));
				int[] seeds = (int[])kSeeds.GetValue(rng);
				h.Int(seeds.Length);
				foreach (int s in seeds)
				{
					h.Int(s);
				}
				return true;
			}

			private static bool RngUtil(ref Hash h)
			{
				ResolveRng();
				return utilRandom != null && KRandomState(utilRandom.GetValue(null), ref h);
			}

			// The stream and the per-germ exposure accumulators it is drawn against, which are
			// [Serialize]d and decide when the next draw happens. Accumulators are visited by
			// germ hash, not dictionary order.
			private static bool RngGerm(ref Hash h)
			{
				ResolveRng();
				GermExposureTracker tracker = GermExposureTracker.Instance;
				if (tracker == null || germRng == null || seededRnd == null)
				{
					return false;
				}
				object seeded = germRng.GetValue(tracker);
				if (seeded == null || !KRandomState(seededRnd.GetValue(seeded), ref h))
				{
					return false;
				}
				var acc = germAccumulation != null
					? germAccumulation.GetValue(tracker) as Dictionary<HashedString, float>
					: null;
				if (acc == null)
				{
					h.Int(-1);
					return true;
				}
				var keys = new List<int>(acc.Count);
				var values = new Dictionary<int, float>(acc.Count);
				foreach (KeyValuePair<HashedString, float> kv in acc)
				{
					keys.Add(kv.Key.HashValue);
					values[kv.Key.HashValue] = kv.Value;
				}
				keys.Sort();
				h.Int(keys.Count);
				foreach (int k in keys)
				{
					h.Int(k);
					h.Float(values[k]);
				}
				return true;
			}

			// ------------------------------------------------------------------ custom SimDLL only

			[DllImport("SimDLL")]
			private static extern uint SIM_DebugRandomState();

			[DllImport("SimDLL")]
			private static extern unsafe int SIM_DebugExtCellStateAll(byte* outBlob, int capacity);

			private static bool? customSim;
			private static bool extUnavailable;
			private static byte[] extBuffer = new byte[0];

			private static bool ProbeCustomSim()
			{
				if (customSim.HasValue)
				{
					return customSim.Value;
				}
				try
				{
					SIM_DebugRandomState();
					customSim = true;
				}
				catch (EntryPointNotFoundException)
				{
					customSim = false;
				}
				catch (DllNotFoundException)
				{
					customSim = false;
				}
				return customSim.Value;
			}

			private static bool RngSim(ref Hash h)
			{
				if (!ReadCustomSim || !ProbeCustomSim())
				{
					return false;
				}
				h.Int((int)SIM_DebugRandomState());
				return true;
			}

			private static unsafe bool ExtCells(ref Hash h)
			{
				if (!ReadCustomSim || extUnavailable || !ProbeCustomSim())
				{
					return false;
				}
				int size;
				try
				{
					size = SIM_DebugExtCellStateAll(null, 0);
				}
				catch (EntryPointNotFoundException)
				{
					extUnavailable = true;
					return false;
				}
				if (size <= 0)
				{
					return false;
				}
				if (extBuffer.Length < size)
				{
					extBuffer = new byte[size];
				}
				int got;
				fixed (byte* p = extBuffer)
				{
					got = SIM_DebugExtCellStateAll(p, extBuffer.Length);
					if (got <= 0 || got > extBuffer.Length)
					{
						return false;
					}
					h.Bytes(p, got);
				}
				return true;
			}

			// ------------------------------------------------------------------ the hash

			private static unsafe uint FloatBits(float f)
			{
				return *(uint*)&f;
			}

			/// <summary>
			/// The digest's hash, defined here exactly so another implementation can reproduce
			/// it: start at the FNV-1a 64 offset basis <c>0xcbf29ce484222325</c>; for each 64-bit
			/// little-endian word <c>w</c>, <c>h = (h ^ w) * 0x100000001b3; h ^= h &gt;&gt; 29</c>.
			/// A byte run is taken eight bytes at a time, its tail zero-padded into one more word,
			/// and its length then folded in as a word of its own. Ints and floats are folded as
			/// one word each, sign-extended and as their exact bits respectively. The fold is what
			/// plain word-wise FNV lacks: without it a change in a word's top bits never reaches
			/// the hash's low bits.
			/// </summary>
			private struct Hash
			{
				private const ulong Offset = 0xcbf29ce484222325UL;
				private const ulong Prime = 0x100000001b3UL;

				public ulong Value;

				public static Hash Create()
				{
					return new Hash { Value = Offset };
				}

				public void Word(ulong w)
				{
					ulong v = (Value ^ w) * Prime;
					Value = v ^ (v >> 29);
				}

				public void Int(int i)
				{
					Word((ulong)(long)i);
				}

				public void Float(float f)
				{
					Word(FloatBits(f));
				}

				public unsafe bool Bytes(byte* p, int n)
				{
					if (p == null || n < 0)
					{
						return false;
					}
					int words = n >> 3;
					ulong* q = (ulong*)p;
					for (int i = 0; i < words; i++)
					{
						Word(q[i]);
					}
					int rest = n & 7;
					if (rest != 0)
					{
						ulong tail = 0;
						byte* t = p + (words << 3);
						for (int i = 0; i < rest; i++)
						{
							tail |= (ulong)t[i] << (8 * i);
						}
						Word(tail);
					}
					Word((ulong)n);
					return true;
				}
			}
		}
	}
}
