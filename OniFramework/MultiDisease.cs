using System;
using System.Runtime.InteropServices;
using HarmonyLib;

namespace OniFramework
{
	/// <summary>How many diseases one cell may hold. <c>oni_sim::ext::MultiDiseasePolicy</c>.</summary>
	public enum MultiDiseasePolicy
	{
		/// <summary>Vanilla: one disease per cell, and the loser of a meeting is destroyed.</summary>
		Vanilla = 0,

		/// <summary>Up to <see cref="MultiDisease.SlotCount"/> coexist; the vanilla merge fires
		/// only when a cell's slots are all full.</summary>
		PerCell = 1
	}

	/// <summary>One disease in one cell. <c>oni_sim::ext::ExtCellDisease</c>, 12 bytes.</summary>
	public struct CellDisease
	{
		/// <summary>The disease table index, as <c>diseaseIdx</c> everywhere else. Never 0xFF in
		/// a returned row.</summary>
		public int DiseaseIdx;

		/// <summary>Germs.</summary>
		public int Count;

		/// <summary>Substeps this slot has held this disease, saturating at 254.</summary>
		public int Infest;
	}

	/// <summary>
	/// One record on <c>sim.extra_disease_consumed</c>: germs a consumer took that the game's own
	/// <c>ConsumedMassInfo</c> has no field to name, or germs of a cell's other
	/// diseases that left with an ore or falling-liquid record the game was handed, which names
	/// one disease only. 16 bytes.
	/// </summary>
	public struct ExtraDiseaseConsumed
	{
		/// <summary>Which kind of consumer or hand-off; says what <see cref="Id"/> means. The two
		/// consumer kinds are the ones <see cref="LiquidPayloadConsumed"/> uses, because they name
		/// the same consumers; <see cref="LiquidPayloadConsumerKind.HandedOffOre"/> and
		/// <see cref="LiquidPayloadConsumerKind.HandedOffFallingLiquid"/> carry a game cell.</summary>
		public LiquidPayloadConsumerKind Kind;

		/// <summary>The consumer: an ElementConsumer's sim handle, or a MassConsumption message's
		/// callback index; for a hand-off, the record's game cell.</summary>
		public int Id;

		/// <summary>The disease table index. Never 0xFF.</summary>
		public int DiseaseIdx;

		/// <summary>Germs, summed over every cell this consumer took from this tick. Always
		/// greater than zero.</summary>
		public int Count;
	}

	/// <summary>
	/// MORE THAN ONE DISEASE IN A CELL (<c>ext::kSetMultiDiseasePolicy</c>).
	///
	/// Vanilla stores one disease per cell: <c>diseaseIdx</c> is a single byte, and when two
	/// diseases meet, one of them is destroyed by an asymmetric fight. That is not an
	/// approximation of contamination, it is a limit of the representation -- which is why a
	/// per-cell smell or contaminant cannot ride the germ grid however much it behaves like one.
	///
	/// <see cref="SetPolicy"/> gives each cell independent slots, each holding what one disease
	/// holds today. THE FACADE IS UNCHANGED: <c>Grid.DiseaseIdx</c>, the germ overlay,
	/// PrimaryElement pickup and every published array keep reporting the DOMINANT disease, so a
	/// mod that never calls this cannot tell the difference, and one that does still sees a sane
	/// single disease everywhere it used to. <see cref="TryReadCell"/> is how you see the rest.
	///
	/// THE ONE PLACE THE FACADE LEAKS is a consumer. An <c>ElementConsumer</c> or a
	/// <c>MassConsumption</c> takes a share of a cell's germs along with its mass and reports
	/// them in <c>ConsumedMassInfo</c> -- a struct the game owns, with room for exactly one
	/// disease. So the dominant one goes out there as it always has, and the others are raised
	/// on <see cref="Consumed"/> instead, keyed by the same consumer. A mod that wants the whole
	/// truth about what a pump drew in subscribes to both.
	///
	/// SAVED. The extra slots are in the save blob (SimDLL save version 20), each with its
	/// germ count, growth remainder and infestation age. The POLICY is not saved, so send
	/// <see cref="SetPolicy"/> every session: a load holds its extra slots until the first frame
	/// that runs physics and installs them only if the policy is on by then. Sent after the load
	/// but before that frame is in time. Sent later, they are gone -- the sim reports how many
	/// it dropped in the game's log.
	/// </summary>
	public static class MultiDisease
	{
		/// <summary><c>ext::kStreamExtraDiseaseConsumed</c>.</summary>
		public const string ConsumedStream = "sim.extra_disease_consumed";

		/// <summary>Bytes per record on that stream.</summary>
		public const int RecordBytes = 16;

		/// <summary>
		/// One consumed record. Raised on the game thread inside <see cref="SimExtFrame.Bound"/>,
		/// once per disease per consumer per tick. The dominant disease is NOT among them: it is
		/// in the <c>ConsumedMassInfo</c> the game already delivers.
		/// </summary>
		public static event Action<ExtraDiseaseConsumed> Consumed;

		/// <summary>The policy last sent, or <see cref="MultiDiseasePolicy.Vanilla"/> if none
		/// has been. The message is queued and not saved, so it is sent once a session.</summary>
		public static MultiDiseasePolicy Policy { get; private set; }

		/// <summary>Records lost to the stream's per-frame byte cap since load.</summary>
		public static long DroppedRecords { get; private set; }

		[DllImport("SimDLL")]
		private static extern int SIM_ExtMultiDiseaseSlots();

		[DllImport("SimDLL")]
		private static extern int SIM_ExtReadCellDiseases(int gameCell,
			[Out] CellDisease[] outRows, int max);

		private static bool installed;
		private static bool unavailable;
		private static int consumedIdx = -1;
		private static long subscribedAtTick = -1;
		private static bool strideWarned;

		/// <summary>Whether <see cref="Install"/> has run.</summary>
		public static bool Installed
		{
			get { return installed; }
		}

		/// <summary>
		/// How many diseases one cell can hold right now: the slot count with the policy on, and
		/// 1 with it off or on a SimDLL that has never heard of it. SIZE YOUR BUFFER FROM THIS
		/// rather than from a compiled-in constant -- the count is deliberately not an ABI value,
		/// so that it can change without a MAJOR bump.
		/// </summary>
		public static int SlotCount
		{
			get
			{
				if (unavailable)
				{
					return 1;
				}
				try
				{
					int n = SIM_ExtMultiDiseaseSlots();
					return n > 0 ? n : 1;
				}
				catch (EntryPointNotFoundException)
				{
					unavailable = true;
					return 1;
				}
				catch (DllNotFoundException)
				{
					unavailable = true;
					return 1;
				}
			}
		}

		/// <summary>
		/// Whether this SimDLL declares the consumer stream. False on a stock SimDLL or an older
		/// custom one, and then <see cref="Consumed"/> never fires.
		/// </summary>
		public static bool Available
		{
			get { return !unavailable && Resolve(); }
		}

		/// <summary>
		/// Turn the policy on or off until the game restarts. Queued, so it lands on the next sim frame;
		/// not saved, so a mod sends it once at startup. Turning it OFF frees the extra slots and
		/// DESTROYS the germs in them -- each cell keeps its dominant disease, which is the one
		/// every vanilla reader was already seeing.
		/// </summary>
		public static unsafe void SetPolicy(MultiDiseasePolicy policy)
		{
			byte[] payload = BitConverter.GetBytes((int)policy);
			fixed (byte* msg = payload)
			{
				global::Sim.SIM_HandleMessage(OniExtMessages.SetMultiDiseasePolicy, payload.Length,
					msg);
			}
			Policy = policy;
		}

		/// <summary>
		/// Every disease in one cell, DOMINANT FIRST. Returns how many the cell holds, which may
		/// exceed <paramref name="rows"/>'s length -- the return value sizes the buffer, it does
		/// not report the copy. 0 for a clean cell, an out-of-range cell, or no sim.
		///
		/// Works with the policy OFF too, returning 0 or 1, so a caller written against it needs
		/// no second code path. Takes the sim's worker barrier: this reads live grid state, so
		/// call it for a tooltip, not for every cell of the grid every frame.
		/// </summary>
		public static int TryReadCell(int gameCell, CellDisease[] rows)
		{
			if (unavailable)
			{
				return 0;
			}
			if (rows == null)
			{
				throw new ArgumentNullException("rows");
			}
			try
			{
				return SIM_ExtReadCellDiseases(gameCell, rows, rows.Length);
			}
			catch (EntryPointNotFoundException)
			{
				unavailable = true;
				return 0;
			}
			catch (DllNotFoundException)
			{
				unavailable = true;
				return 0;
			}
		}

		/// <summary>
		/// Install the per-tick drain: <see cref="SimExtFrame.Install"/>, then subscribe the
		/// stream and decode it on every bound frame. Idempotent, so several mods can ask.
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
			SimExtFrame.Install(harmony);
			SimExtFrame.Bound += OnBound;
			installed = true;
		}

		private static bool Resolve()
		{
			if (consumedIdx >= 0)
			{
				return true;
			}
			consumedIdx = SimExtEventStreams.Find(ConsumedStream);
			return consumedIdx >= 0;
		}

		private static void OnBound()
		{
			if (unavailable || !Resolve())
			{
				return;
			}
			SimExtFrame.PublishedStream consumed;
			bool have = SimExtFrame.TryGetStream(ConsumedStream, out consumed);
			// Subscription is queued and lands two binds later. A world the sim re-initialised
			// has forgotten it, so a stream still missing well after the last request is asked
			// for again. Subscribing twice is harmless.
			if (!have)
			{
				if (subscribedAtTick < 0 || SimExtFrame.TickId - subscribedAtTick > 4)
				{
					SimExtEventStreams.Subscribe(consumedIdx, true);
					subscribedAtTick = SimExtFrame.TickId;
				}
				return;
			}
			Drain(consumed);
		}

		private static void Drain(SimExtFrame.PublishedStream stream)
		{
			Action<ExtraDiseaseConsumed> handler = Consumed;
			if (handler == null || !stream.IsCurrent || stream.Count <= 0)
			{
				return;
			}
			if (stream.Stride != RecordBytes)
			{
				// The record shape changed under this build. Decoding anyway would hand out
				// plausible nonsense. Said once, not every tick.
				if (strideWarned)
				{
					return;
				}
				strideWarned = true;
				FrameworkLog.Error("MultiDisease: " + ConsumedStream + " has stride "
					+ stream.Stride + ", expected " + RecordBytes + ". Not decoding.");
				return;
			}
			DroppedRecords += stream.Dropped;
			for (int i = 0; i < stream.Count; i++)
			{
				int o = i * RecordBytes;
				ExtraDiseaseConsumed r = default(ExtraDiseaseConsumed);
				r.Kind = (LiquidPayloadConsumerKind)Marshal.ReadInt32(stream.Data, o);
				r.Id = Marshal.ReadInt32(stream.Data, o + 4);
				r.DiseaseIdx = Marshal.ReadInt32(stream.Data, o + 8);
				r.Count = Marshal.ReadInt32(stream.Data, o + 12);
				try
				{
					handler(r);
				}
				catch (Exception e)
				{
					// One handler's bug must not cost the records after it: these germs have
					// already left the grid, and this is the only place they are ever seen.
					FrameworkLog.Error("MultiDisease: a Consumed handler threw: " + e);
				}
			}
		}
	}
}
