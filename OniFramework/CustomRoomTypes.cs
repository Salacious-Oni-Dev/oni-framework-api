using System;
using System.Collections.Generic;
using Database;
using HarmonyLib;

namespace OniFramework
{
	/// <summary>
	/// Room types a mod adds to Klei's own room system, including types whose conditions read the
	/// air.
	///
	/// A registered type is an ordinary Klei <see cref="RoomType"/>, added to
	/// <c>Db.Get().RoomTypes</c> when the database builds it, so the room overlay, the room
	/// criteria tooltip and <c>RoomTypes.GetRoomType</c> all treat it as one of Klei's. A type
	/// with <see cref="CustomRoomTypeSpec.UpgradeOf"/> set is appended to that type's
	/// <c>upgrade_paths</c>, the mechanism Klei's Barracks-to-Bedroom upgrade uses, so Klei's own
	/// <c>HasAmbiguousRoomType</c> picks the upgrade when all of its conditions hold and the base
	/// type when only some do. Buildings that ask for the base type (a <see cref="RoomTracker"/>
	/// with <c>requiredRoomType</c>) are satisfied in the upgrade too.
	///
	/// WHY A WATCHER. Klei recomputes a room's type only when its walls or buildings change
	/// (<c>RoomProber.Sim1000ms</c> refreshes dirty cavities only). A condition on the air, such as
	/// <see cref="AtmosphereConstraints.RelativeHumidityAtLeast"/>, would therefore be read once
	/// and never again. Every <see cref="WatchPeriodSeconds"/>, each room whose primary condition
	/// for some air-conditioned type holds has its air re-read and its type re-picked by Klei's
	/// own <c>GetRoomType</c>, and only a room whose answer changed is rebuilt
	/// (<c>RoomProber.UpdateRoom</c>). A room with no candidate anchor building is never read.
	///
	/// Register from a mod's <c>OnLoad</c>; the database is built after every mod has loaded.
	/// </summary>
	public static class CustomRoomTypes
	{
		/// <summary>How often rooms with an air condition are re-read, in game seconds.</summary>
		public const float WatchPeriodSeconds = 4f;

		private static readonly List<CustomRoomTypeSpec> Pending = new List<CustomRoomTypeSpec>();
		private static readonly Dictionary<string, RoomType> Built = new Dictionary<string, RoomType>();

		// Klei id of a base type -> the registered types that count as it.
		private static readonly Dictionary<string, List<string>> CountsAsIndex = new Dictionary<string, List<string>>();

		// Registered types that carry at least one AtmosphereConstraints rule.
		private static readonly List<RoomType> AirConditioned = new List<RoomType>();

		private static float sinceLastWatch;

		/// <summary>Whether the database has already been built (a late Register is refused).</summary>
		public static bool DatabaseBuilt { get; private set; }

		/// <summary>
		/// Queues <paramref name="spec"/> to be added to Klei's room types when the database is
		/// built. Throws on a missing id, a duplicate id, or a call after the database exists: a
		/// room type that silently fails to appear is a type a player builds for and never gets.
		/// </summary>
		public static void Register(CustomRoomTypeSpec spec)
		{
			if (spec == null || string.IsNullOrEmpty(spec.Id))
			{
				throw new ArgumentException("a custom room type needs an Id");
			}
			if (spec.Primary == null)
			{
				throw new ArgumentException($"custom room type {spec.Id} needs a Primary constraint");
			}
			if (DatabaseBuilt)
			{
				throw new InvalidOperationException($"custom room type {spec.Id} registered after "
					+ "the database was built; register from your mod's OnLoad");
			}
			foreach (CustomRoomTypeSpec queued in Pending)
			{
				if (queued.Id == spec.Id)
				{
					throw new ArgumentException($"custom room type {spec.Id} is already registered");
				}
			}
			Pending.Add(spec);
		}

		/// <summary>The built Klei room type for a registered id, or null before the database exists.</summary>
		public static RoomType Get(string id)
		{
			return id != null && Built.TryGetValue(id, out RoomType type) ? type : null;
		}

		/// <summary>
		/// Whether <paramref name="go"/> stands in a room whose type is <paramref name="roomTypeId"/>
		/// (exactly that type, not one that counts as it). The check a workable makes to give a
		/// room bonus, the way Klei's <c>RelaxationPoint</c> checks for a Massage Clinic.
		/// </summary>
		public static bool IsIn(UnityEngine.GameObject go, string roomTypeId)
		{
			if (go == null || Game.Instance == null || Game.Instance.roomProber == null)
			{
				return false;
			}
			Room room = Game.Instance.roomProber.GetRoomOfGameObject(go);
			return room != null && room.roomType != null && room.roomType.Id == roomTypeId;
		}

		/// <summary>
		/// Whether a room of type <paramref name="actual"/> satisfies a building that asks for
		/// <paramref name="requiredId"/>: the same type, or a registered type with
		/// <see cref="CustomRoomTypeSpec.UpgradeOf"/> = <paramref name="requiredId"/>.
		/// </summary>
		public static bool CountsAs(RoomType actual, string requiredId)
		{
			if (actual == null || requiredId == null)
			{
				return false;
			}
			if (actual.Id == requiredId)
			{
				return true;
			}
			return CountsAsIndex.TryGetValue(requiredId, out List<string> ids) && ids.Contains(actual.Id);
		}

		private static void Build(RoomTypes set)
		{
			DatabaseBuilt = true;
			foreach (CustomRoomTypeSpec spec in Pending)
			{
				try
				{
					BuildOne(set, spec);
				}
				catch (Exception e)
				{
					Debug.LogWarning($"[OniFramework] CustomRoomTypes: room type {spec.Id} was not "
						+ "added: " + e);
				}
			}
		}

		private static void BuildOne(RoomTypes set, CustomRoomTypeSpec spec)
		{
			RoomConstraints.Constraint primary = spec.Primary();
			RoomConstraints.Constraint[] additional = spec.Additional != null
				? spec.Additional()
				: new RoomConstraints.Constraint[0];
			RoomTypeCategory category = (spec.CategoryId != null
				? Db.Get().RoomTypeCategories.TryGet(spec.CategoryId)
				: null) ?? Db.Get().RoomTypeCategories.Recreation;
			RoomDetails.Detail[] details = spec.Details ?? new[] { RoomDetails.SIZE, RoomDetails.BUILDING_COUNT };

			var type = new RoomType(spec.Id, spec.Name ?? spec.Id, spec.Description ?? "",
				spec.Tooltip ?? "", spec.Effect ?? "", category, primary, additional, details,
				spec.Priority, null, spec.SingleAssignee, spec.PriorityBuildingUse, null, spec.SortKey);
			set.Add(type);
			Built[spec.Id] = type;

			bool air = false;
			foreach (RoomConstraints.Constraint constraint in additional)
			{
				if (AtmosphereConstraints.Bind(constraint, spec.Id))
				{
					air = true;
				}
			}
			if (AtmosphereConstraints.Bind(primary, spec.Id))
			{
				air = true;
			}
			if (air)
			{
				AirConditioned.Add(type);
			}

			if (!string.IsNullOrEmpty(spec.UpgradeOf))
			{
				RoomType baseType = set.TryGet(spec.UpgradeOf);
				if (baseType == null)
				{
					Debug.LogWarning($"[OniFramework] CustomRoomTypes: {spec.Id} upgrades "
						+ $"{spec.UpgradeOf}, which is not a room type; it counts as nothing else");
				}
				else
				{
					RoomType[] paths = baseType.upgrade_paths;
					var grown = new List<RoomType>(paths ?? new RoomType[0]) { type };
					Traverse.Create(baseType).Property("upgrade_paths").SetValue(grown.ToArray());
					if (!CountsAsIndex.TryGetValue(spec.UpgradeOf, out List<string> ids))
					{
						ids = new List<string>();
						CountsAsIndex[spec.UpgradeOf] = ids;
					}
					ids.Add(spec.Id);
				}
			}
			Debug.Log($"[OniFramework] CustomRoomTypes: added room type {spec.Id}"
				+ (string.IsNullOrEmpty(spec.UpgradeOf) ? "" : $" (counts as {spec.UpgradeOf})")
				+ (air ? ", with air conditions re-read every " + WatchPeriodSeconds + " s" : ""));
		}

		/// <summary>
		/// One pass of the air watcher. Rooms are collected first, because
		/// <c>UpdateRoom</c> replaces the room object in the prober's own list.
		/// </summary>
		private static void Watch()
		{
			RoomProber prober = Game.Instance != null ? Game.Instance.roomProber : null;
			if (prober == null || AirConditioned.Count == 0)
			{
				return;
			}
			var changed = new List<CavityInfo>();
			foreach (Room room in prober.rooms)
			{
				if (room == null || room.cavity == null)
				{
					continue;
				}
				bool candidate = false;
				foreach (RoomType type in AirConditioned)
				{
					if (type.primary_constraint.isSatisfied(room))
					{
						candidate = true;
						break;
					}
				}
				if (!candidate)
				{
					AtmosphereConstraints.Forget(room.cavity);
					continue;
				}
				AtmosphereConstraints.Refresh(room);
				RoomType now = Db.Get().RoomTypes.GetRoomType(room);
				if (now != room.roomType)
				{
					changed.Add(room.cavity);
				}
			}
			foreach (CavityInfo cavity in changed)
			{
				prober.UpdateRoom(cavity);
			}
		}

		[HarmonyPatch(typeof(RoomTypes), MethodType.Constructor, typeof(ResourceSet))]
		internal static class RoomTypes_Ctor_AddRegistered
		{
			private static void Postfix(RoomTypes __instance)
			{
				Build(__instance);
			}
		}

		[HarmonyPatch(typeof(RoomProber), nameof(RoomProber.Sim1000ms))]
		internal static class RoomProber_Sim1000ms_WatchAir
		{
			private static void Postfix(float dt)
			{
				sinceLastWatch += dt;
				if (sinceLastWatch < WatchPeriodSeconds)
				{
					return;
				}
				sinceLastWatch = 0f;
				try
				{
					Watch();
				}
				catch (Exception e)
				{
					Debug.LogWarning("[OniFramework] CustomRoomTypes: air watcher failed: " + e);
				}
			}
		}

		// A building asking for a base room is satisfied in a type that counts as it.
		[HarmonyPatch(typeof(RoomTracker), nameof(RoomTracker.IsInCorrectRoom))]
		internal static class RoomTracker_IsInCorrectRoom_CountsAs
		{
			private static void Postfix(RoomTracker __instance, ref bool __result)
			{
				if (!__result && __instance.room != null
					&& CountsAs(__instance.room.roomType, __instance.requiredRoomType))
				{
					__result = true;
				}
			}
		}

		// ...and loses the "not in the recommended room" status item Klei just set on it.
		[HarmonyPatch(typeof(RoomTracker), "OnUpdateRoom")]
		internal static class RoomTracker_OnUpdateRoom_CountsAs
		{
			private static void Postfix(RoomTracker __instance)
			{
				Room room = __instance.room;
				if (room == null || room.roomType == null || room.roomType.Id == __instance.requiredRoomType
					|| !CountsAs(room.roomType, __instance.requiredRoomType))
				{
					return;
				}
				KSelectable selectable = __instance.GetComponent<KSelectable>();
				if (selectable == null)
				{
					return;
				}
				Traverse guid = Traverse.Create(__instance).Field("statusItemGuid");
				guid.SetValue(selectable.RemoveStatusItem(guid.GetValue<Guid>()));
			}
		}
	}

	/// <summary>
	/// What <see cref="CustomRoomTypes.Register"/> takes: Klei's own <see cref="RoomType"/>
	/// fields, plus <see cref="UpgradeOf"/>. The constraints are factories because Klei's
	/// <c>RoomConstraints</c> statics, and anything built from them, are only safe to touch once
	/// the database is being built.
	/// </summary>
	public sealed class CustomRoomTypeSpec
	{
		/// <summary>The room type id, unique across Klei's and every mod's.</summary>
		public string Id;

		/// <summary>Display name, description, criteria tooltip and effect line, as Klei's types have.</summary>
		public string Name;
		public string Description;
		public string Tooltip;
		public string Effect;

		/// <summary>A <c>Db.Get().RoomTypeCategories</c> id; Recreation when null or unknown.</summary>
		public string CategoryId;

		/// <summary>The condition that makes a room a candidate (usually "has building X").</summary>
		public Func<RoomConstraints.Constraint> Primary;

		/// <summary>Every other condition, Klei's (size, decor) and <see cref="AtmosphereConstraints"/> alike.</summary>
		public Func<RoomConstraints.Constraint[]> Additional;

		/// <summary>The room details panel rows; size and building count when null.</summary>
		public RoomDetails.Detail[] Details;

		/// <summary>Klei's priority: higher wins when two types' conditions all hold.</summary>
		public int Priority;

		/// <summary>The Klei room type id this type is an upgrade of and counts as (e.g. "RecRoom").</summary>
		public string UpgradeOf;

		public bool SingleAssignee;
		public bool PriorityBuildingUse;
		public int SortKey;
	}
}
