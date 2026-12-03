using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// Which way the contents of one pipe tile are going, for an overlay to draw.
	/// Each side carries the kilograms a second leaving the tile through it; a tile in a
	/// straight run has one side set, a tile where a run splits has two.
	/// </summary>
	public struct PipeCellFlow
	{
		public float Down;
		public float Left;
		public float Right;
		public float Up;

		/// <summary>What is moving.</summary>
		public SimHashes Element;

		/// <summary>Conduit ticks (one a second of game time) since this tile last moved
		/// anything: 0 on the tick it moved, rising while it stands still, and the reading is
		/// dropped after <see cref="PipeFlowField.FadeTicks"/>. An overlay fades with it.</summary>
		public int StaleTicks;

		/// <summary>True when the direction was worked out from the ports of a run the
		/// framework levels as one pressure (<see cref="GasMixtureFacade.EqualizePipeNetwork"/>),
		/// false when it is what vanilla's own mover did on the tile.</summary>
		public bool Levelled;

		public float Total
		{
			get { return Down + Left + Right + Up; }
		}
	}

	/// <summary>
	/// THE FLOW DIRECTION OF EVERY PIPE TILE, AND WHAT EACH BUILDING PUTS IN OR TAKES OUT AT ITS
	/// PORT. The pipe and vent overlays show an arrow for the flow direction on each tile, because
	/// pipes and vents can now connect to buildings that allow both flow directions
	/// (<see cref="ReversibleConduitPort"/>). A port
	/// icon says what a port may do; this says what the pipe is doing.
	///
	/// TWO SOURCES, because ONI has two kinds of run.
	///
	/// A VANILLA RUN moves its contents with <c>ConduitFlow.UpdateConduit</c>, once a second, and
	/// records on every tile the direction it moved that tick
	/// (<c>SOAInfo.SetLastFlowInfo</c>, cleared at <c>BeginFrame</c>). That record is read
	/// right after the move, from a conduit updater at <c>ConduitFlowPriority.First</c>
	/// (<c>Sim200ms</c> calls the updaters after <c>EndFrame</c>), so the arrow is what the
	/// pipe did, not a guess. The newest tick wins outright -- no averaging -- so a run that
	/// reverses (an airlock's vent turning from Inward to Outward) shows the reversal on the
	/// first tick after it; a tile that stops moving keeps its last direction for
	/// <see cref="FadeTicks"/> ticks, with <see cref="PipeCellFlow.StaleTicks"/> counting up.
	///
	/// A LEVELLED RUN (<see cref="GasMixtureFacade.ManagedConduitCells"/> /
	/// <see cref="GasMixtureFacade.ManagedLiquidConduitCells"/>) has vanilla's mover switched off
	/// and is one pressure, as a Stationeers pipe network is one atmosphere, so no tile records a
	/// move. Its flow is solved instead, from what the buildings on it put in and took out: every
	/// <c>ConduitFlow.AddElement</c> and <c>RemoveElement</c> is tallied at its cell (the port),
	/// the run's net gain or loss is spread evenly over its tiles (the whole run rises or falls
	/// together, which is what levelling does), and the rest is carried from the ports that put
	/// in to the ports that took out along a spanning tree of the run. On a run without a loop --
	/// nearly every pipe -- that is the only flow that balances, so it is exact; on a loop the
	/// split between the two ways round is the tree's, not a resistance solve.
	///
	/// THE VANILLA BULGE ON A LEVELLED RUN. Vanilla shows a moving pipe by sliding each tile's
	/// blob toward the tile it moved to (ConduitFlowVisualizer, from the same last-move record).
	/// A levelled run never moved, so it showed still blobs; the solved direction is written back
	/// into that record each tick, and vanilla's own visual moves along it again.
	///
	/// A BUILDING THAT REACHES ALONG ITS RUN. Inside an <see cref="AttributeTo"/> scope, an add
	/// or a remove at a tile other than the port is mass that crossed the run between the two in
	/// that instant (Mod 1's vents put a whole airlock's 4 kg into the line in one tick, spread
	/// over every tile with room, and the mover then has nothing left to move). It is drawn as
	/// such: along the path between port and tile, as a move of that tick. Found in the first
	/// IC10AIRLOCK run with arrows: the vent's burst showed both ways and the pipe
	/// beside it showed nothing.
	///
	/// WHAT IS NOT COUNTED. Writes through <c>ConduitFlow.SetContents</c> (levelling itself,
	/// condensate, a few Mod 1 devices that move cargo their own way) are not port traffic and do
	/// not show. Solid conveyors are not covered.
	/// </summary>
	public static class PipeFlowField
	{
		/// <summary>Conduit ticks a still tile keeps its last arrow.</summary>
		public static int FadeTicks = 3;

		/// <summary>Below this a side or a port counts as not moving, kg a second.</summary>
		public const float MinKgPerSecond = 1e-5f;

		private sealed class Sides
		{
			public float Down, Left, Right, Up;
			public SimHashes Element;
			public int Stale;
		}

		private sealed class Port
		{
			public float KgPerSecond;
			public SimHashes Element;
			public int Stale;
		}

		private sealed class Layer
		{
			public ConduitFlow Flow;
			public readonly Dictionary<int, Sides> Moved = new Dictionary<int, Sides>();
			public readonly Dictionary<int, Sides> Levelled = new Dictionary<int, Sides>();
			public readonly Dictionary<int, Port> Ports = new Dictionary<int, Port>();
			// Signed kg put in (+) or taken out (-) at a cell since the last tick, and the species.
			public readonly Dictionary<int, float> Pending = new Dictionary<int, float>();
			public readonly Dictionary<int, SimHashes> PendingElement = new Dictionary<int, SimHashes>();
			// Mass a scoped building moved between its port and another tile of its run since the
			// last tick, keyed (from, to): it travelled the pipe between them, so it is drawn there.
			public readonly Dictionary<long, float> Transits = new Dictionary<long, float>();
			public readonly Dictionary<long, SimHashes> TransitElement = new Dictionary<long, SimHashes>();
			public System.Action<float> Updater;
		}

		private static readonly Layer gas = new Layer();
		private static readonly Layer liquid = new Layer();
		private static bool installed;

		/// <summary>Patches the two ConduitFlow calls a port goes through and the conduit tick.
		/// Idempotent; a consumer calls it once at load.</summary>
		public static void Install(Harmony harmony)
		{
			if (installed)
			{
				return;
			}
			installed = true;
			// Declared in the patch table.
			PatchTable.Declare(harmony.Id, typeof(ConduitFlow), "AddElement", null,
				PatchKind.Postfix, typeof(PipeFlowField), nameof(AddElementPostfix));
			PatchTable.Declare(harmony.Id, typeof(ConduitFlow), "RemoveElement",
				new[] { typeof(ConduitFlow.Conduit), typeof(float) },
				PatchKind.Postfix, typeof(PipeFlowField), nameof(RemoveElementPostfix));
			PatchTable.Declare(harmony.Id, typeof(ConduitFlow), "Sim200ms", null,
				PatchKind.Prefix, typeof(PipeFlowField), nameof(Sim200msPrefix));
		}

		/// <summary>The flow out of <paramref name="cell"/>'s pipe tile. False when the tile
		/// has none to show (no conduit, or still for longer than <see cref="FadeTicks"/>).</summary>
		public static bool TryGetCellFlow(int cell, PipeContentType type, out PipeCellFlow flow)
		{
			flow = default(PipeCellFlow);
			Layer layer = type == PipeContentType.Liquid ? liquid : gas;
			Sides sides;
			bool levelled = false;
			if (!layer.Moved.TryGetValue(cell, out sides))
			{
				if (!layer.Levelled.TryGetValue(cell, out sides))
				{
					return false;
				}
				levelled = true;
			}
			flow.Down = sides.Down;
			flow.Left = sides.Left;
			flow.Right = sides.Right;
			flow.Up = sides.Up;
			flow.Element = sides.Element;
			flow.StaleTicks = sides.Stale;
			flow.Levelled = levelled;
			return true;
		}

		/// <summary>What the buildings at <paramref name="cell"/> put into its pipe tile (+) or
		/// took out of it (-) on the last conduit tick, kg a second. False when nothing has
		/// for longer than <see cref="FadeTicks"/>.</summary>
		public static bool TryGetPortTraffic(int cell, PipeContentType type, out float kgPerSecond,
			out SimHashes element, out int staleTicks)
		{
			kgPerSecond = 0f;
			element = SimHashes.Vacuum;
			staleTicks = 0;
			Layer layer = type == PipeContentType.Liquid ? liquid : gas;
			Port port;
			if (!layer.Ports.TryGetValue(cell, out port))
			{
				return false;
			}
			kgPerSecond = port.KgPerSecond;
			element = port.Element;
			staleTicks = port.Stale;
			return true;
		}

		/// <summary>
		/// Counts every add and remove inside the scope at <paramref name="portCell"/>, whatever
		/// tile of the run they touched. For a building that reaches past its own port tile into
		/// the rest of its run (Mod 1's vents fall back to the first tile that holds gas, or
		/// will take it), so its traffic shows at its port, where an overlay draws it.
		/// <c>using (PipeFlowField.AttributeTo(cell)) { ... }</c>; scopes do not nest.
		/// </summary>
		public static PortScope AttributeTo(int portCell)
		{
			attributeCell = portCell;
			return new PortScope();
		}

		/// <summary>The scope <see cref="AttributeTo"/> opens; disposing it closes it.</summary>
		public struct PortScope : System.IDisposable
		{
			public void Dispose()
			{
				attributeCell = -1;
			}
		}

		[System.ThreadStatic] private static int attributeCell;

		private static int TallyCell(int cell)
		{
			// ThreadStatic fields start at 0 on every thread, so 0 (the grid's corner, never a
			// pipe) and -1 both mean "no scope".
			return attributeCell > 0 ? attributeCell : cell;
		}

		private static Layer LayerOf(ConduitFlow flow)
		{
			if (Game.Instance == null)
			{
				return null;
			}
			if (ReferenceEquals(flow, Game.Instance.gasConduitFlow))
			{
				return gas;
			}
			if (ReferenceEquals(flow, Game.Instance.liquidConduitFlow))
			{
				return liquid;
			}
			return null;
		}

		/// <summary>Port traffic written through <c>SetContents</c> rather than AddElement /
		/// RemoveElement (GasMixtureFacade.AddToGasRun / RemoveFromGasRun): + into the pipe.</summary>
		internal static void RecordPortTraffic(ConduitFlow flow, int cell, float signedKg, SimHashes element)
		{
			if (!installed || signedKg == 0f)
			{
				return;
			}
			Layer layer = LayerOf(flow);
			if (layer != null)
			{
				Tally(layer, TallyCell(cell), signedKg, element);
			}
		}

		private static void Tally(Layer layer, int cell, float signedKg, SimHashes element)
		{
			float sum;
			layer.Pending.TryGetValue(cell, out sum);
			layer.Pending[cell] = sum + signedKg;
			if (element != SimHashes.Vacuum)
			{
				layer.PendingElement[cell] = element;
			}
		}

		// Inside an AttributeTo scope a tile other than the port was touched: the mass crossed
		// the run between the two.
		private static void Transit(Layer layer, int touched, bool intoPipe, float kg, SimHashes element)
		{
			int port = attributeCell;
			if (port <= 0 || touched == port || kg <= 0f)
			{
				return;
			}
			int from = intoPipe ? port : touched;
			int to = intoPipe ? touched : port;
			long key = ((long)from << 32) | (uint)to;
			float sum;
			layer.Transits.TryGetValue(key, out sum);
			layer.Transits[key] = sum + kg;
			layer.TransitElement[key] = element;
		}

		private static void AddElementPostfix(ConduitFlow __instance, int cell_idx, SimHashes element,
			float __result)
		{
			try
			{
				if (__result <= 0f)
				{
					return;
				}
				Layer layer = LayerOf(__instance);
				if (layer != null)
				{
					Tally(layer, TallyCell(cell_idx), __result, element);
					Transit(layer, cell_idx, true, __result, element);
				}
			}
			catch (System.Exception e)
			{
				FrameworkLog.Warn("PipeFlowField AddElement tally: " + e.Message);
			}
		}

		private static void RemoveElementPostfix(ConduitFlow __instance, ConduitFlow.Conduit conduit,
			ConduitFlow.ConduitContents __result)
		{
			try
			{
				if (__result.mass <= 0f || conduit.idx < 0)
				{
					return;
				}
				Layer layer = LayerOf(__instance);
				if (layer != null)
				{
					int cell = __instance.soaInfo.GetCell(conduit.idx);
					Tally(layer, TallyCell(cell), -__result.mass, __result.element);
					Transit(layer, cell, false, __result.mass, __result.element);
				}
			}
			catch (System.Exception e)
			{
				FrameworkLog.Warn("PipeFlowField RemoveElement tally: " + e.Message);
			}
		}

		// A reloaded game builds new ConduitFlows; the updater goes on whichever one is live.
		private static void Sim200msPrefix(ConduitFlow __instance)
		{
			Layer layer = LayerOf(__instance);
			if (layer == null || ReferenceEquals(layer.Flow, __instance))
			{
				return;
			}
			layer.Flow = __instance;
			layer.Moved.Clear();
			layer.Levelled.Clear();
			layer.Ports.Clear();
			layer.Pending.Clear();
			layer.PendingElement.Clear();
			layer.Transits.Clear();
			layer.TransitElement.Clear();
			Layer captured = layer;
			layer.Updater = dt => OnConduitTick(captured);
			__instance.AddConduitUpdater(layer.Updater, ConduitFlowPriority.First);
		}

		private static void OnConduitTick(Layer layer)
		{
			try
			{
				SampleMoves(layer);
				CarryTransits(layer);
				FoldPorts(layer);
				SolveLevelled(layer);
				WriteVanillaRecord(layer);
			}
			catch (System.Exception e)
			{
				FrameworkLog.Warn("PipeFlowField tick: " + e.Message);
			}
		}

		private static readonly List<int> scratch = new List<int>();

		// The vanilla mover's record of this tick, read just after the move.
		private static void SampleMoves(Layer layer)
		{
			ConduitFlow flow = layer.Flow;
			scratch.Clear();
			foreach (KeyValuePair<int, Sides> entry in layer.Moved)
			{
				entry.Value.Stale++;
				if (entry.Value.Stale > FadeTicks)
				{
					scratch.Add(entry.Key);
				}
			}
			foreach (int cell in scratch)
			{
				layer.Moved.Remove(cell);
			}
			int count = flow.soaInfo.NumEntries;
			for (int idx = 0; idx < count; idx++)
			{
				ConduitFlow.ConduitFlowInfo info = flow.soaInfo.GetLastFlowInfo(idx);
				if (info.direction == ConduitFlow.FlowDirections.None || info.contents.mass <= 0f)
				{
					continue;
				}
				int cell = flow.soaInfo.GetCell(idx);
				Sides sides;
				if (!layer.Moved.TryGetValue(cell, out sides))
				{
					sides = new Sides();
					layer.Moved[cell] = sides;
				}
				sides.Down = sides.Left = sides.Right = sides.Up = 0f;
				float kg = info.contents.mass;
				switch (info.direction)
				{
					case ConduitFlow.FlowDirections.Down: sides.Down = kg; break;
					case ConduitFlow.FlowDirections.Left: sides.Left = kg; break;
					case ConduitFlow.FlowDirections.Right: sides.Right = kg; break;
					case ConduitFlow.FlowDirections.Up: sides.Up = kg; break;
				}
				sides.Element = info.contents.element;
				sides.Stale = 0;
			}
		}

		private static readonly Dictionary<int, int> pathParent = new Dictionary<int, int>();

		// Each transit drawn along the run: a BFS from its start to its end over joined conduits,
		// then every tile on the path sends the mass on to the next. Added on top of what the
		// mover did this tick, as moves of this tick.
		private static void CarryTransits(Layer layer)
		{
			if (layer.Transits.Count == 0)
			{
				return;
			}
			IUtilityNetworkMgr manager = ReferenceEquals(layer, gas)
				? (IUtilityNetworkMgr)Game.Instance.gasConduitSystem
				: (IUtilityNetworkMgr)Game.Instance.liquidConduitSystem;
			HashSet<int> managed = ReferenceEquals(layer, gas)
				? GasMixtureFacade.ManagedConduitCells : GasMixtureFacade.ManagedLiquidConduitCells;
			foreach (KeyValuePair<long, float> transit in layer.Transits)
			{
				int from = (int)(transit.Key >> 32);
				int to = (int)(uint)transit.Key;
				if (managed.Contains(from))
				{
					// A levelled run: SolveLevelled draws it from the port's traffic, and the
					// transit would draw the same mass a second time.
					continue;
				}
				SimHashes element;
				layer.TransitElement.TryGetValue(transit.Key, out element);
				pathParent.Clear();
				bfs.Clear();
				bfs.Enqueue(from);
				pathParent[from] = -1;
				bool found = false;
				while (bfs.Count > 0 && !found)
				{
					int cell = bfs.Dequeue();
					UtilityConnections links = manager.GetConnections(cell, false);
					for (int d = 0; d < 4; d++)
					{
						if ((links & Bit[d]) == 0)
						{
							continue;
						}
						int next = Grid.OffsetCell(cell, StepX[d], StepY[d]);
						if (!Grid.IsValidCell(next) || pathParent.ContainsKey(next) || !layer.Flow.HasConduit(next)
							|| (manager.GetConnections(next, false) & Back[d]) == 0)
						{
							continue;
						}
						pathParent[next] = cell;
						if (next == to)
						{
							found = true;
							break;
						}
						bfs.Enqueue(next);
					}
				}
				if (!found)
				{
					continue;
				}
				for (int cell = to; pathParent[cell] >= 0; cell = pathParent[cell])
				{
					int up = pathParent[cell];
					Sides sides;
					if (!layer.Moved.TryGetValue(up, out sides))
					{
						sides = new Sides();
						layer.Moved[up] = sides;
					}
					if (sides.Stale != 0)
					{
						sides.Down = sides.Left = sides.Right = sides.Up = 0f;
						sides.Stale = 0;
					}
					sides.Element = element;
					int dx = Grid.CellColumn(cell) - Grid.CellColumn(up);
					int dy = Grid.CellRow(cell) - Grid.CellRow(up);
					if (dx < 0) sides.Left += transit.Value;
					else if (dx > 0) sides.Right += transit.Value;
					else if (dy < 0) sides.Down += transit.Value;
					else sides.Up += transit.Value;
				}
			}
			layer.Transits.Clear();
			layer.TransitElement.Clear();
		}

		private static void FoldPorts(Layer layer)
		{
			scratch.Clear();
			foreach (KeyValuePair<int, Port> entry in layer.Ports)
			{
				entry.Value.Stale++;
				if (entry.Value.Stale > FadeTicks)
				{
					scratch.Add(entry.Key);
				}
			}
			foreach (int cell in scratch)
			{
				layer.Ports.Remove(cell);
			}
			foreach (KeyValuePair<int, float> entry in layer.Pending)
			{
				if (Mathf.Abs(entry.Value) < MinKgPerSecond)
				{
					continue;
				}
				Port port;
				if (!layer.Ports.TryGetValue(entry.Key, out port))
				{
					port = new Port();
					layer.Ports[entry.Key] = port;
				}
				port.KgPerSecond = entry.Value;
				SimHashes element;
				port.Element = layer.PendingElement.TryGetValue(entry.Key, out element) ? element : SimHashes.Vacuum;
				port.Stale = 0;
			}
			layer.Pending.Clear();
			layer.PendingElement.Clear();
		}

		private static readonly Queue<int> bfs = new Queue<int>();
		private static readonly Dictionary<int, int> parent = new Dictionary<int, int>();
		private static readonly List<int> order = new List<int>();
		private static readonly Dictionary<int, float> subtree = new Dictionary<int, float>();
		private static readonly HashSet<int> visited = new HashSet<int>();

		private static readonly int[] StepX = { 0, -1, 1, 0 };
		private static readonly int[] StepY = { -1, 0, 0, 1 };
		private static readonly UtilityConnections[] Bit =
		{
			UtilityConnections.Down, UtilityConnections.Left, UtilityConnections.Right, UtilityConnections.Up,
		};
		private static readonly UtilityConnections[] Back =
		{
			UtilityConnections.Up, UtilityConnections.Right, UtilityConnections.Left, UtilityConnections.Down,
		};

		// Each levelled run once a tick: net port traffic, minus the run's even share of its own
		// gain or loss, carried along a BFS tree from the ports that put in to those that took out.
		private static void SolveLevelled(Layer layer)
		{
			layer.Levelled.Clear();
			bool isGas = ReferenceEquals(layer, gas);
			HashSet<int> managed = isGas ? GasMixtureFacade.ManagedConduitCells : GasMixtureFacade.ManagedLiquidConduitCells;
			if (managed.Count == 0)
			{
				return;
			}
			IUtilityNetworkMgr manager = isGas
				? (IUtilityNetworkMgr)Game.Instance.gasConduitSystem
				: (IUtilityNetworkMgr)Game.Instance.liquidConduitSystem;
			visited.Clear();
			foreach (int start in managed)
			{
				if (visited.Contains(start) || !layer.Flow.HasConduit(start))
				{
					continue;
				}
				bfs.Clear();
				parent.Clear();
				order.Clear();
				bfs.Enqueue(start);
				visited.Add(start);
				parent[start] = -1;
				while (bfs.Count > 0)
				{
					int cell = bfs.Dequeue();
					order.Add(cell);
					UtilityConnections links = manager.GetConnections(cell, false);
					for (int d = 0; d < 4; d++)
					{
						if ((links & Bit[d]) == 0)
						{
							continue;
						}
						int next = Grid.OffsetCell(cell, StepX[d], StepY[d]);
						if (!Grid.IsValidCell(next) || visited.Contains(next) || !layer.Flow.HasConduit(next)
							|| (manager.GetConnections(next, false) & Back[d]) == 0)
						{
							continue;
						}
						visited.Add(next);
						parent[next] = cell;
						bfs.Enqueue(next);
					}
				}
				float net = 0f;
				bool any = false;
				SimHashes element = SimHashes.Vacuum;
				foreach (int cell in order)
				{
					Port port;
					if (layer.Ports.TryGetValue(cell, out port) && port.Stale == 0)
					{
						net += port.KgPerSecond;
						any = true;
						if (element == SimHashes.Vacuum)
						{
							element = port.Element;
						}
					}
				}
				if (!any)
				{
					continue;
				}
				if (element == SimHashes.Vacuum)
				{
					element = layer.Flow.GetContents(start).element;
				}
				float share = net / order.Count;
				subtree.Clear();
				for (int i = order.Count - 1; i >= 0; i--)
				{
					int cell = order[i];
					Port port;
					float own = (layer.Ports.TryGetValue(cell, out port) && port.Stale == 0 ? port.KgPerSecond : 0f) - share;
					float sum;
					subtree.TryGetValue(cell, out sum);
					sum += own;
					subtree[cell] = sum;
					int up = parent[cell];
					if (up < 0)
					{
						continue;
					}
					float upSum;
					subtree.TryGetValue(up, out upSum);
					subtree[up] = upSum + sum;
					// Positive: the tile's side of the tree has more put in than it keeps, so it
					// sends the surplus toward its parent; negative, the parent sends it down.
					if (Mathf.Abs(sum) < MinKgPerSecond)
					{
						continue;
					}
					int from = sum > 0f ? cell : up;
					int to = sum > 0f ? up : cell;
					AddSide(layer, from, to, Mathf.Abs(sum), element);
				}
			}
		}

		// The levelled run's flow, handed back to vanilla's own pipe visual: the record a vanilla
		// tile's move leaves (SOAInfo.SetLastFlowInfo) is what ConduitFlowVisualizer slides each
		// tile's blob along, the "caterpillar" a moving pipe shows; with the mover off a levelled
		// run never wrote one, so its blobs sat still. Only the two visualizers read that record,
		// and BeginFrame clears it every tick, so this changes what is drawn and nothing else.
		// One direction a tile, the biggest; the arrows show a split's both sides.
		private static void WriteVanillaRecord(Layer layer)
		{
			foreach (KeyValuePair<int, Sides> entry in layer.Levelled)
			{
				Sides sides = entry.Value;
				ConduitFlow.FlowDirections direction = ConduitFlow.FlowDirections.Down;
				float best = sides.Down;
				if (sides.Left > best) { best = sides.Left; direction = ConduitFlow.FlowDirections.Left; }
				if (sides.Right > best) { best = sides.Right; direction = ConduitFlow.FlowDirections.Right; }
				if (sides.Up > best) { best = sides.Up; direction = ConduitFlow.FlowDirections.Up; }
				if (best < MinKgPerSecond)
				{
					continue;
				}
				int idx = layer.Flow.GetConduit(entry.Key).idx;
				if (idx < 0)
				{
					continue;
				}
				ConduitFlow.ConduitContents contents = layer.Flow.GetContents(entry.Key);
				if (contents.mass <= 0f)
				{
					continue;
				}
				layer.Flow.soaInfo.SetLastFlowInfo(idx, direction, ref contents);
			}
		}

		private static void AddSide(Layer layer, int from, int to, float kg, SimHashes element)
		{
			Sides sides;
			if (!layer.Levelled.TryGetValue(from, out sides))
			{
				sides = new Sides { Element = element };
				layer.Levelled[from] = sides;
			}
			int dx = Grid.CellColumn(to) - Grid.CellColumn(from);
			int dy = Grid.CellRow(to) - Grid.CellRow(from);
			if (dx < 0)
			{
				sides.Left += kg;
			}
			else if (dx > 0)
			{
				sides.Right += kg;
			}
			else if (dy < 0)
			{
				sides.Down += kg;
			}
			else
			{
				sides.Up += kg;
			}
		}
	}
}
