using System;
using UnityEngine;

namespace OniFramework
{
	/// <summary>One <c>SimMessages.AddRemoveSubstance</c> call: the 9-argument overload's arguments.</summary>
	public struct SubstanceAdd
	{
		public int Cell;
		public ushort ElementIdx;
		public CellAddRemoveSubstanceEvent Event;
		public float Mass;
		public float Temperature;
		public byte DiseaseIdx;
		public int DiseaseCount;
		public bool DoVerticalSolidDisplacement;
		public int CallbackIdx;
	}

	/// <summary>
	/// Managed element chokepoints as events: a
	/// managed hook; what backs it may move into the SimDLL without changing it.
	///
	/// <b>SUBSTANCE ADDS.</b> Every emitter in the game -- geysers, plants, buildings, critters --
	/// puts mass into a cell through <c>SimMessages.AddRemoveSubstance</c> (the ushort-element
	/// overload; the SimHashes one forwards to it). Before R2, Mod 1 rewrote some adds from a prefix
	/// and Mod 6 counted them from another, so whether Mod 6 counted a packet Mod 1 then vetoed
	/// depended on load order. Here the two are separate stages: <see cref="SubstanceAdding"/>
	/// handlers run first and may rewrite the add or veto it; <see cref="SubstanceAdded"/> handlers
	/// then see only what was actually sent.
	///
	/// <b>BREATHS.</b> <c>CO2Manager.SpawnBreath</c>, the duplicant exhalation, the same way:
	/// <see cref="BreathSpawning"/> may take a breath over (Mod 1 puts it straight into a room's
	/// mixture), <see cref="BreathSpawned"/> observes every breath and whether vanilla spawned it.
	///
	/// Each event owns one patch, applied at its first subscription; handlers run in subscription
	/// order, and one that throws is logged and skipped (<see cref="HookList{T}"/>). These run on
	/// hot paths: keep handlers cheap and return early.
	/// </summary>
	public static class ElementChokepoints
	{
		/// <summary>May rewrite <paramref name="add"/>. Return false to veto it: the message is not sent
		/// and no later <see cref="SubstanceAdding"/> handler runs.</summary>
		public delegate bool SubstanceAddingHandler(ref SubstanceAdd add);

		/// <summary>Observes a sent add. <paramref name="add"/> is read-only.</summary>
		public delegate void SubstanceAddedHandler(in SubstanceAdd add);

		/// <summary>May take the breath over. Return false when the handler has dealt with it: vanilla's
		/// puff is not spawned and no later <see cref="BreathSpawning"/> handler runs.</summary>
		public delegate bool BreathSpawningHandler(Vector3 position, float mass, float temperature, bool flip);

		/// <summary>Observes a breath. <paramref name="spawnedByVanilla"/> is false when a handler (or
		/// another mod's prefix) took it over.</summary>
		public delegate void BreathSpawnedHandler(Vector3 position, float mass, float temperature, bool spawnedByVanilla);

		// Declared in the patch table. The argument types are written at each call, not in a shared array, so
		// asmdiff can read them from the dll.
		private static readonly HookList<SubstanceAddingHandler> substanceAdding = new HookList<SubstanceAddingHandler>(
			"ElementChokepoints.SubstanceAdding",
			h => PatchTable.Declare(PatchTable.OwnerOf(typeof(ElementChokepoints).Assembly),
				typeof(SimMessages), "AddRemoveSubstance", new[]
				{
					typeof(int), typeof(ushort), typeof(CellAddRemoveSubstanceEvent), typeof(float), typeof(float),
					typeof(byte), typeof(int), typeof(bool), typeof(int),
				}, PatchKind.Prefix,
				typeof(ElementChokepoints), nameof(AddPrefix), PatchFlags.Lazy));

		private static readonly HookList<SubstanceAddedHandler> substanceAdded = new HookList<SubstanceAddedHandler>(
			"ElementChokepoints.SubstanceAdded",
			h => PatchTable.Declare(PatchTable.OwnerOf(typeof(ElementChokepoints).Assembly),
				typeof(SimMessages), "AddRemoveSubstance", new[]
				{
					typeof(int), typeof(ushort), typeof(CellAddRemoveSubstanceEvent), typeof(float), typeof(float),
					typeof(byte), typeof(int), typeof(bool), typeof(int),
				}, PatchKind.Postfix,
				typeof(ElementChokepoints), nameof(AddPostfix), PatchFlags.Lazy));

		private static readonly HookList<BreathSpawningHandler> breathSpawning = new HookList<BreathSpawningHandler>(
			"ElementChokepoints.BreathSpawning",
			h => PatchTable.Declare(PatchTable.OwnerOf(typeof(ElementChokepoints).Assembly),
				typeof(CO2Manager), "SpawnBreath", null, PatchKind.Prefix,
				typeof(ElementChokepoints), nameof(BreathPrefix), PatchFlags.Lazy));

		private static readonly HookList<BreathSpawnedHandler> breathSpawned = new HookList<BreathSpawnedHandler>(
			"ElementChokepoints.BreathSpawned",
			h => PatchTable.Declare(PatchTable.OwnerOf(typeof(ElementChokepoints).Assembly),
				typeof(CO2Manager), "SpawnBreath", null, PatchKind.Postfix,
				typeof(ElementChokepoints), nameof(BreathPostfix), PatchFlags.Lazy));

		/// <summary>Before each substance add; see <see cref="SubstanceAddingHandler"/>.</summary>
		public static event SubstanceAddingHandler SubstanceAdding
		{
			add { substanceAdding.Add(value); }
			remove { substanceAdding.Remove(value); }
		}

		/// <summary>After each substance add the game actually sent.</summary>
		public static event SubstanceAddedHandler SubstanceAdded
		{
			add { substanceAdded.Add(value); }
			remove { substanceAdded.Remove(value); }
		}

		/// <summary>Before each duplicant breath; see <see cref="BreathSpawningHandler"/>.</summary>
		public static event BreathSpawningHandler BreathSpawning
		{
			add { breathSpawning.Add(value); }
			remove { breathSpawning.Remove(value); }
		}

		/// <summary>After each duplicant breath, taken over or not.</summary>
		public static event BreathSpawnedHandler BreathSpawned
		{
			add { breathSpawned.Add(value); }
			remove { breathSpawned.Remove(value); }
		}

		// ------------------------------------------------------------------ the patches

		private static bool AddPrefix(ref int gameCell, ref ushort elementIdx, ref CellAddRemoveSubstanceEvent ev,
			ref float mass, ref float temperature, ref byte disease_idx, ref int disease_count,
			ref bool do_vertical_solid_displacement, ref int callbackIdx)
		{
			SubstanceAddingHandler[] handlers = substanceAdding.Handlers;
			if (handlers.Length == 0)
			{
				return true;
			}
			var add = new SubstanceAdd
			{
				Cell = gameCell, ElementIdx = elementIdx, Event = ev, Mass = mass, Temperature = temperature,
				DiseaseIdx = disease_idx, DiseaseCount = disease_count,
				DoVerticalSolidDisplacement = do_vertical_solid_displacement, CallbackIdx = callbackIdx,
			};
			foreach (SubstanceAddingHandler h in handlers)
			{
				bool keep;
				try
				{
					keep = h(ref add);
				}
				catch (Exception e)
				{
					substanceAdding.Fail(h, e);
					continue;
				}
				if (!keep)
				{
					return false;
				}
			}
			gameCell = add.Cell;
			elementIdx = add.ElementIdx;
			ev = add.Event;
			mass = add.Mass;
			temperature = add.Temperature;
			disease_idx = add.DiseaseIdx;
			disease_count = add.DiseaseCount;
			do_vertical_solid_displacement = add.DoVerticalSolidDisplacement;
			callbackIdx = add.CallbackIdx;
			return true;
		}

		private static void AddPostfix(bool __runOriginal, int gameCell, ushort elementIdx, CellAddRemoveSubstanceEvent ev,
			float mass, float temperature, byte disease_idx, int disease_count, bool do_vertical_solid_displacement,
			int callbackIdx)
		{
			// Vetoed, here or by another mod's prefix: nothing was sent.
			if (!__runOriginal)
			{
				return;
			}
			SubstanceAddedHandler[] handlers = substanceAdded.Handlers;
			if (handlers.Length == 0)
			{
				return;
			}
			var add = new SubstanceAdd
			{
				Cell = gameCell, ElementIdx = elementIdx, Event = ev, Mass = mass, Temperature = temperature,
				DiseaseIdx = disease_idx, DiseaseCount = disease_count,
				DoVerticalSolidDisplacement = do_vertical_solid_displacement, CallbackIdx = callbackIdx,
			};
			foreach (SubstanceAddedHandler h in handlers)
			{
				try
				{
					h(in add);
				}
				catch (Exception e)
				{
					substanceAdded.Fail(h, e);
				}
			}
		}

		private static bool BreathPrefix(Vector3 position, float mass, float temperature, bool flip)
		{
			foreach (BreathSpawningHandler h in breathSpawning.Handlers)
			{
				bool keep;
				try
				{
					keep = h(position, mass, temperature, flip);
				}
				catch (Exception e)
				{
					breathSpawning.Fail(h, e);
					continue;
				}
				if (!keep)
				{
					return false;
				}
			}
			return true;
		}

		private static void BreathPostfix(bool __runOriginal, Vector3 position, float mass, float temperature)
		{
			foreach (BreathSpawnedHandler h in breathSpawned.Handlers)
			{
				try
				{
					h(position, mass, temperature, __runOriginal);
				}
				catch (Exception e)
				{
					breathSpawned.Fail(h, e);
				}
			}
		}
	}
}
