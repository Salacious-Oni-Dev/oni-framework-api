using System;
using System.Collections.Generic;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// One value a building offers on a data network: a logic type, named as Stationeers names it
	/// (<c>"Setting"</c>, <c>"Pressure"</c>, <c>"RatioOxygen"</c>), with how to read it and, if a
	/// program may change it, how to write it. See <see cref="DataDevices"/>.
	/// </summary>
	public sealed class DataDeviceValue
	{
		/// <summary>The logic type's name, exactly as the automation mod's tables spell it.</summary>
		public readonly string LogicType;

		/// <summary>Reads the value. Null when the entry only writes, or hides the type.</summary>
		public readonly Func<double> Read;

		/// <summary>
		/// Asked on every read, when not null: while it returns false the type is not readable
		/// at all, and a program that reads it gets the same error as for a type the building
		/// never had. Stationeers' <c>RequiredPower</c> is readable only while a device draws
		/// power; this is how a value like that is offered.
		/// </summary>
		public readonly Func<bool> Readable;

		/// <summary>Writes the value. Null when programs may only read it.</summary>
		public readonly Action<double> Write;

		/// <summary>
		/// True when the entry takes the type away: whatever the automation mod's own reading of
		/// the building's vanilla components would have offered under this name is not offered.
		/// </summary>
		public readonly bool Hidden;

		internal DataDeviceValue(string logicType, Func<double> read, Func<bool> readable, Action<double> write, bool hidden)
		{
			LogicType = logicType;
			Read = read;
			Readable = readable;
			Write = write;
			Hidden = hidden;
		}
	}

	/// <summary>
	/// What one building offers a data network, filled in by a mod's describer
	/// (<see cref="DataDevices.Register"/>) or by a component of the building
	/// (<see cref="IDataDeviceSource"/>). Entries are kept in the order given; when two name the
	/// same logic type, the later one is the one that counts, read and write separately.
	/// </summary>
	public sealed class DataDeviceMap
	{
		private readonly List<DataDeviceValue> values = new List<DataDeviceValue>();

		/// <summary>Every entry, in the order given.</summary>
		public IList<DataDeviceValue> Values
		{
			get { return values.AsReadOnly(); }
		}

		/// <summary>
		/// Offer <paramref name="logicType"/> for reading. <paramref name="readable"/>, when
		/// given, is asked on every read (see <see cref="DataDeviceValue.Readable"/>).
		/// </summary>
		public DataDeviceMap Read(string logicType, Func<double> read, Func<bool> readable = null)
		{
			if (!string.IsNullOrEmpty(logicType) && read != null)
			{
				values.Add(new DataDeviceValue(logicType, read, readable, null, false));
			}
			return this;
		}

		/// <summary>Offer <paramref name="logicType"/> for writing.</summary>
		public DataDeviceMap Write(string logicType, Action<double> write)
		{
			if (!string.IsNullOrEmpty(logicType) && write != null)
			{
				values.Add(new DataDeviceValue(logicType, null, null, write, false));
			}
			return this;
		}

		/// <summary>Offer <paramref name="logicType"/> for both.</summary>
		public DataDeviceMap ReadWrite(string logicType, Func<double> read, Action<double> write)
		{
			return Read(logicType, read).Write(logicType, write);
		}

		/// <summary>
		/// Take <paramref name="logicType"/> away, read and write, including what the automation
		/// mod would have offered under that name from the building's vanilla components. An
		/// entry for the same type given after this one offers it again.
		/// </summary>
		public DataDeviceMap Hide(string logicType)
		{
			if (!string.IsNullOrEmpty(logicType))
			{
				values.Add(new DataDeviceValue(logicType, null, null, null, true));
			}
			return this;
		}
	}

	/// <summary>
	/// Describes the building it is on to a data network. Put on a component of your own
	/// building: the automation mod asks every component of a finished building that implements
	/// this, after the describers registered for its prefab, in component order.
	/// </summary>
	public interface IDataDeviceSource
	{
		/// <summary>Add this building's values to <paramref name="map"/>.</summary>
		void DescribeDataDevice(DataDeviceMap map);
	}

	/// <summary>Fills <paramref name="map"/> for <paramref name="building"/>, a finished building.</summary>
	public delegate void DataDeviceDescriber(GameObject building, DataDeviceMap map);

	/// <summary>
	/// THE DATA-DEVICE REGISTRY: how a mod makes its buildings, or any building, readable and
	/// writable by programmable automation over a data network, without referencing the
	/// automation mod. The automation mod (Flagship 3, Mod 5: IC10) is the consumer; it holds the
	/// logic types' numbers, so values are named here, never numbered.
	///
	/// <para>What a building offers is, in order: what the automation mod reads off its vanilla
	/// components (On, Power, the side screen's Setting, what it stores, ...); then every describer
	/// registered for its prefab, in registration order; then every
	/// <see cref="IDataDeviceSource"/> component on it. A later entry for a logic type replaces an
	/// earlier one; <see cref="DataDeviceMap.Hide"/> removes one.</para>
	///
	/// <para>Lifetime: the consumer describes a building once, the first time a program reaches
	/// it after the building is finished or the game is loaded, and keeps the result while the
	/// building stands. The functions given are called from the game's main thread, on the
	/// program's tick, as often as a program reads or writes; keep them cheap and close over the
	/// building's own components. A name the consumer's tables do not have is skipped and logged
	/// once by the consumer.</para>
	///
	/// <para>Not offered yet: slots, a memory stack (<c>get</c>/<c>put</c>), reagents
	/// (<c>lr</c>). Each would arrive as a MINOR version.</para>
	/// </summary>
	public static class DataDevices
	{
		private static readonly Dictionary<string, List<DataDeviceDescriber>> byPrefab =
			new Dictionary<string, List<DataDeviceDescriber>>();

		/// <summary>
		/// Goes up by one on every registration, so a consumer that caches described buildings
		/// can tell that its cache is older than the registry.
		/// </summary>
		public static int Revision { get; private set; }

		/// <summary>Prefab ids with at least one describer registered.</summary>
		public static IEnumerable<string> RegisteredPrefabs
		{
			get { return byPrefab.Keys; }
		}

		/// <summary>
		/// Describe every finished <paramref name="prefabId"/> building (its
		/// <c>KPrefabID.PrefabTag</c> name, e.g. <c>"GasPump"</c>) with
		/// <paramref name="describer"/>. Several describers may be registered for one prefab, by
		/// one mod or several; all run, in order. Register from <c>OnLoad</c> or a
		/// <c>Db.Initialize</c> postfix, before a save loads.
		/// </summary>
		public static void Register(string prefabId, DataDeviceDescriber describer)
		{
			if (string.IsNullOrEmpty(prefabId) || describer == null)
			{
				return;
			}
			List<DataDeviceDescriber> list;
			if (!byPrefab.TryGetValue(prefabId, out list))
			{
				list = new List<DataDeviceDescriber>();
				byPrefab[prefabId] = list;
			}
			list.Add(describer);
			Revision++;
		}

		/// <summary>
		/// For the consumer: fill <paramref name="map"/> for <paramref name="building"/> from its
		/// prefab's describers, then its <see cref="IDataDeviceSource"/> components. Returns true
		/// when anything was asked. A describer that throws is logged and skipped; the others
		/// still run.
		/// </summary>
		public static bool Describe(GameObject building, DataDeviceMap map)
		{
			if (building == null || map == null)
			{
				return false;
			}
			bool asked = false;
			KPrefabID id = building.GetComponent<KPrefabID>();
			List<DataDeviceDescriber> list;
			if (id != null && byPrefab.TryGetValue(id.PrefabTag.Name, out list))
			{
				foreach (DataDeviceDescriber describer in list)
				{
					asked = true;
					try
					{
						describer(building, map);
					}
					catch (Exception e)
					{
						FrameworkLog.Warn("DataDevices: a describer for " + id.PrefabTag.Name + " threw: " + e);
					}
				}
			}
			foreach (IDataDeviceSource source in building.GetComponents<IDataDeviceSource>())
			{
				asked = true;
				try
				{
					source.DescribeDataDevice(map);
				}
				catch (Exception e)
				{
					FrameworkLog.Warn("DataDevices: " + source.GetType().Name + " on " + building.name + " threw: " + e);
				}
			}
			return asked;
		}
	}
}
