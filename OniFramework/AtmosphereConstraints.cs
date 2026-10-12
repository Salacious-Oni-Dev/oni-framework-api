using System.Collections.Generic;

namespace OniFramework
{
	/// <summary>
	/// Room conditions on the AIR, as ordinary Klei <see cref="RoomConstraints.Constraint"/>s a
	/// <see cref="CustomRoomTypeSpec"/> can list beside Klei's own.
	///
	/// Each reads a per-room snapshot of the air, taken from the sim's own room aggregate
	/// (<see cref="SimRooms.TryGetAggregate"/>, one barrier per room): the room's mass-weighted gas
	/// temperature, each species' total mass, and whether the room is promoted with its gas in the
	/// mixture. Relative humidity is the room's own: the species' partial pressure over the whole
	/// room's gas volume, at that temperature, over its saturation pressure from
	/// <see cref="MaterialPropertyRegistry.TryGetSaturationPressurePa"/>. A vanilla room has no
	/// humidity in this sense (one gas per cell is all there is), so it reads 0 and fails a
	/// humidity condition.
	///
	/// HYSTERESIS. Each rule has an ENTER threshold and a looser STAY threshold. Stay applies while
	/// the room's last assigned type is the type the rule belongs to, so a room sitting on the line
	/// does not flip its type every watcher pass.
	///
	/// The snapshot is taken by <see cref="CustomRoomTypes"/>' watcher every
	/// <see cref="CustomRoomTypes.WatchPeriodSeconds"/>, and on demand when Klei evaluates a room
	/// the watcher has not read yet, and only ever for rooms holding a candidate anchor building.
	/// </summary>
	public static class AtmosphereConstraints
	{
		/// <summary>One room's air as the conditions read it.</summary>
		public sealed class Snapshot
		{
			/// <summary>The room's temperature, mass-weighted over both layers (the sim's aggregate), K; 0 if massless.</summary>
			public float TemperatureK;

			/// <summary>Total gas mass per element index across the room.</summary>
			public readonly Dictionary<int, float> MassByElement = new Dictionary<int, float>();

			/// <summary>Every open cell's room is mixture-owned.</summary>
			public bool Sealed;

			/// <summary>Open (non-solid) cells the snapshot covered.</summary>
			public int OpenCells;

			/// <summary>Game time it was taken.</summary>
			public float TakenAt;

			/// <summary>The room type assigned when it was taken (for the STAY thresholds).</summary>
			public string TypeAtSnapshot;
		}

		private abstract class Rule
		{
			public string OwnerTypeId;
			public abstract bool Holds(Snapshot air, bool stay);
		}

		private sealed class HumidityRule : Rule
		{
			public SimHashes Species;
			public float Enter;
			public float Stay;

			public override bool Holds(Snapshot air, bool stay)
			{
				return RelativeHumidity(air, Species) >= (stay ? Stay : Enter);
			}
		}

		private sealed class TemperatureRule : Rule
		{
			public float Lo;
			public float Hi;
			public float StayMargin;

			public override bool Holds(Snapshot air, bool stay)
			{
				float m = stay ? StayMargin : 0f;
				return air.TemperatureK > 0f && air.TemperatureK >= Lo - m && air.TemperatureK <= Hi + m;
			}
		}

		private sealed class SealedRule : Rule
		{
			public override bool Holds(Snapshot air, bool stay)
			{
				return air.Sealed;
			}
		}

		private static readonly Dictionary<RoomConstraints.Constraint, Rule> Rules =
			new Dictionary<RoomConstraints.Constraint, Rule>();

		private static readonly Dictionary<CavityInfo, Snapshot> Snapshots =
			new Dictionary<CavityInfo, Snapshot>();

		/// <summary>
		/// The room's <paramref name="species"/> relative humidity is at least
		/// <paramref name="enter"/> (0..1) to become the type, and at least <paramref name="stay"/>
		/// to remain it.
		/// </summary>
		public static RoomConstraints.Constraint RelativeHumidityAtLeast(SimHashes species, float enter, float stay,
			string name, string description)
		{
			return Make(new HumidityRule { Species = species, Enter = enter, Stay = stay }, name, description);
		}

		/// <summary>
		/// The room's gas temperature lies in <paramref name="lo"/>..<paramref name="hi"/> K to become
		/// the type, and within <paramref name="stayMarginK"/> more on either side to remain it.
		/// </summary>
		public static RoomConstraints.Constraint GasTemperatureBetween(float lo, float hi, float stayMarginK,
			string name, string description)
		{
			return Make(new TemperatureRule { Lo = lo, Hi = hi, StayMargin = stayMarginK }, name, description);
		}

		/// <summary>Every open cell of the room is in a mixture-owned (sealed, promoted) room.</summary>
		public static RoomConstraints.Constraint SealedMixtureRoom(string name, string description)
		{
			return Make(new SealedRule(), name, description);
		}

		/// <summary>The room's last snapshot, or null if it has none.</summary>
		public static Snapshot Read(Room room)
		{
			return room != null && room.cavity != null && Snapshots.TryGetValue(room.cavity, out Snapshot s) ? s : null;
		}

		/// <summary>
		/// Reads the room's air now (one sim barrier) and keeps it as the room's snapshot. For a
		/// building that acts on its own room's air, such as a humidistat; the conditions
		/// themselves read the watcher's snapshot.
		/// </summary>
		public static Snapshot Measure(Room room)
		{
			if (room == null || room.cavity == null)
			{
				return null;
			}
			Snapshots.TryGetValue(room.cavity, out Snapshot previous);
			Snapshot fresh = Take(room);
			if (fresh.TypeAtSnapshot == null && previous != null)
			{
				fresh.TypeAtSnapshot = previous.TypeAtSnapshot;
			}
			Snapshots[room.cavity] = fresh;
			return fresh;
		}

		/// <summary>
		/// The room-wide relative humidity of <paramref name="species"/> in a snapshot, 0..~1; 0 for
		/// a room with no mixture, none of the species, or a species with no saturation curve.
		/// </summary>
		public static float RelativeHumidity(Snapshot air, SimHashes species)
		{
			if (air == null || air.TemperatureK <= 0f || air.OpenCells <= 0)
			{
				return 0f;
			}
			Element element = ElementLoader.FindElementByHash(species);
			if (element == null)
			{
				return 0f;
			}
			int idx = ElementLoader.elements.IndexOf(element);
			if (!air.MassByElement.TryGetValue(idx, out float kg) || kg <= 0f)
			{
				return 0f;
			}
			if (!MaterialPropertyRegistry.TryGetSaturationPressurePa(species, air.TemperatureK, out float psat)
				|| psat <= 0f)
			{
				return 0f;
			}
			float volume = air.OpenCells * PipeNetworkFacade.LiveCellVolumeM3;
			if (!GasMixtureFacade.TryComputePressure(new[] { idx }, new[] { kg }, air.TemperatureK, volume,
				out float partialPa))
			{
				return 0f;
			}
			return partialPa / psat;
		}

		internal static bool Bind(RoomConstraints.Constraint constraint, string ownerTypeId)
		{
			if (constraint == null || !Rules.TryGetValue(constraint, out Rule rule))
			{
				return false;
			}
			rule.OwnerTypeId = ownerTypeId;
			return true;
		}

		internal static void Forget(CavityInfo cavity)
		{
			Snapshots.Remove(cavity);
		}

		internal static void Refresh(Room room)
		{
			Snapshots[room.cavity] = Take(room);
		}

		private static RoomConstraints.Constraint Make(Rule rule, string name, string description)
		{
			RoomConstraints.Constraint constraint = null;
			constraint = new RoomConstraints.Constraint(null, room => Evaluate(rule, room), 1,
				name ?? "", description ?? "");
			Rules[constraint] = rule;
			return constraint;
		}

		private static bool Evaluate(Rule rule, Room room)
		{
			if (room == null || room.cavity == null)
			{
				return false;
			}
			float now = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0f;
			if (!Snapshots.TryGetValue(room.cavity, out Snapshot air)
				|| now - air.TakenAt > CustomRoomTypes.WatchPeriodSeconds)
			{
				Snapshot fresh = Take(room);
				// Klei evaluates a rebuilt room before giving it a type, so a retake there sees
				// none; the cavity's previous type is still the one the STAY thresholds are for.
				if (fresh.TypeAtSnapshot == null && air != null)
				{
					fresh.TypeAtSnapshot = air.TypeAtSnapshot;
				}
				air = fresh;
				Snapshots[room.cavity] = air;
			}
			bool stay = rule.OwnerTypeId != null && air.TypeAtSnapshot == rule.OwnerTypeId;
			return rule.Holds(air, stay);
		}

		private static Snapshot Take(Room room)
		{
			var air = new Snapshot
			{
				TakenAt = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0f,
				TypeAtSnapshot = room.roomType != null ? room.roomType.Id : null,
			};
			List<int> cells = room.cavity.cells;
			if (cells == null)
			{
				return air;
			}
			int probe = -1;
			foreach (int cell in cells)
			{
				if (Grid.IsValidCell(cell) && !Grid.Solid[cell])
				{
					probe = cell;
					break;
				}
			}
			// One sim barrier for the whole room: the sim's own room graph, summed natively
			// (SIM_RoomAggregate). Klei's cavity picks the room; the sim says what is in it.
			if (probe < 0 || !SimRooms.TryGetAggregate(probe, out SimRooms.RoomAggregate agg))
			{
				return air;
			}
			air.OpenCells = agg.CellCount;
			air.TemperatureK = agg.TemperatureK;
			for (int i = 0; i < agg.SpeciesCount; i++)
			{
				air.MassByElement[agg.SpeciesAt(i)] = agg.MassKgAt(i);
			}
			// Sealed: promoted, and its gas is in the mixture, not left behind in the vanilla layer
			// (a bare PromoteRoom flips ownership without absorbing; 1 % slack for a stray cell).
			float total = agg.MixtureMassKg + agg.VanillaMassKg;
			air.Sealed = agg.Owned && agg.VanillaMassKg <= 0.01f * total + 0.001f;
			return air;
		}
	}
}
