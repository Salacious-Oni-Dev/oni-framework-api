using System;
using System.Collections;
using HarmonyLib;
using KSerialization;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// A pipe port that can change direction while the game runs: an input (the network's sink)
	/// or an output (its source), switched by the building that owns it. Gas, liquid and solid.
	///
	/// WHY ONI NEEDS THIS. A vanilla building's port is an input or an output by its def
	/// (<c>BuildingDef.InputConduitType</c> / <c>OutputConduitType</c>), and
	/// <c>BuildingConduitEndpoints.AddEndpoint</c> registers it with the conduit network manager
	/// as a <c>FlowUtilityNetwork.NetworkItem</c> of <c>Endpoint.Sink</c> or <c>Endpoint.Source</c>.
	/// <c>ConduitFlow</c> then builds each network's permitted directions as a graph from its
	/// sources to its sinks (<c>ConduitFlow.Network</c>, <c>Graph.Build</c>), and the contents of a
	/// vanilla pipe move only along that graph. Nothing in a def can say "either way". Stationeers'
	/// devices can (its <c>ActiveVent</c> is one device with a <c>Mode</c>), and a pipe there is
	/// one atmosphere with no direction at all.
	///
	/// HOW. The same thing vanilla's own <c>JetSuitLocker</c> and <c>WarpConduitSender</c> do for
	/// their extra ports: this component registers its own <c>NetworkItem</c> at the port cell,
	/// and the building's def declares no conduit type at all. Changing direction removes the item
	/// and adds it back with the other role. The network manager marks itself dirty on both calls
	/// and <c>ConduitFlow</c> rebuilds that network's graph on its next update, so a vanilla run
	/// reverses with the port. On a run Mod 1 levels as one pressure
	/// (<c>GasMixtureFacade.EqualizePipeNetwork</c>), direction never mattered and still does not.
	///
	/// WHAT IT DOES NOT DO. It moves no matter. The building adds to its port cell while it is a
	/// source and takes from it while it is a sink (<c>ConduitFlow.AddElement</c> /
	/// <c>RemoveElement</c>), as Mod 1's vents already do; this component only tells the network
	/// which of the two the building is now.
	///
	/// THE ICON. The overlay's port icon is built once per building from <see cref="ISecondaryInput"/>
	/// (<c>BuildingCellVisualizer.DefinePorts</c>), so the port first draws as an input. The
	/// visualizer keeps its ports in a list it reads again on every draw, and this component turns
	/// its entry into an output icon, with the output colours, while the port is a source.
	///
	/// USE. Add it in <c>DoPostConfigureComplete</c> with <see cref="portInfo"/> set (an unrotated
	/// offset, as for <c>ConduitSecondaryInput</c>) and <see cref="sourceByDefault"/> for a newly
	/// built one; leave the def's <c>InputConduitType</c> and <c>OutputConduitType</c> at None.
	/// Call <see cref="SetSource"/> to switch. The role is saved.
	/// </summary>
	[SerializationConfig(MemberSerialization.OptIn)]
	public sealed class ReversibleConduitPort : KMonoBehaviour, ISecondaryInput
	{
		/// <summary>The conduit type and the port's offset from the building's origin, unrotated.</summary>
		[SerializeField]
		public ConduitPortInfo portInfo;

		/// <summary>The role a newly built port starts in. A loaded one keeps its saved role.</summary>
		[SerializeField]
		public bool sourceByDefault;

		[Serialize]
		private bool isSource;

		private FlowUtilityNetwork.NetworkItem item;

		/// <summary>Raised after the role changes, with the port. Not raised by load.</summary>
		public event Action<ReversibleConduitPort> RoleChanged;

		/// <summary>True while the port is an output (the network's source).</summary>
		public bool IsSource => isSource;

		/// <summary>The cell the port is on; -1 until the building has spawned.</summary>
		public int PortCell { get; private set; } = -1;

		public ConduitType ConduitType => portInfo.conduitType;

		protected override void OnPrefabInit()
		{
			base.OnPrefabInit();
			// Before the saved fields are applied, so a loaded port overwrites this.
			isSource = sourceByDefault;
		}

		protected override void OnSpawn()
		{
			base.OnSpawn();
			Building building = GetComponent<Building>();
			PortCell = Grid.OffsetCell(Grid.PosToCell(transform.GetPosition()),
				building != null ? building.GetRotatedOffset(portInfo.offset) : portInfo.offset);
			Register();
			RefreshIcon();
		}

		protected override void OnCleanUp()
		{
			Unregister();
			base.OnCleanUp();
		}

		/// <summary>
		/// Makes the port an output (true) or an input (false). Does nothing when it already is.
		/// The network is rebuilt on the conduit system's next update, not in this call.
		/// </summary>
		public void SetSource(bool source)
		{
			if (source == isSource)
			{
				return;
			}
			isSource = source;
			if (PortCell >= 0)
			{
				Register();
				RefreshIcon();
			}
			RoleChanged?.Invoke(this);
		}

		public bool HasSecondaryConduitType(ConduitType type)
		{
			return portInfo != null && portInfo.conduitType == type;
		}

		public CellOffset GetSecondaryConduitOffset(ConduitType type)
		{
			return HasSecondaryConduitType(type) ? portInfo.offset : CellOffset.none;
		}

		private IUtilityNetworkMgr Manager()
		{
			return portInfo.conduitType == ConduitType.Solid
				? (IUtilityNetworkMgr)Game.Instance.solidConduitSystem
				: Conduit.GetNetworkManager(portInfo.conduitType);
		}

		private void Register()
		{
			Unregister();
			item = new FlowUtilityNetwork.NetworkItem(portInfo.conduitType, isSource ? Endpoint.Source : Endpoint.Sink,
				PortCell, gameObject);
			Manager().AddToNetworks(PortCell, item, is_endpoint: true);
		}

		private void Unregister()
		{
			if (item == null)
			{
				return;
			}
			if (Game.Instance == null)
			{
				item = null;
				return;
			}
			Manager().RemoveFromNetworks(item.Cell, item, is_endpoint: true);
			item = null;
		}

		// EntityCellVisualizer.ports and its PortEntry are protected; the entry for this port is
		// the one whose offset is ours and whose type is this conduit type's In or Out.
		private void RefreshIcon()
		{
			EntityCellVisualizer visualizer = GetComponent<EntityCellVisualizer>();
			if (visualizer == null)
			{
				return;
			}
			EntityCellVisualizer.Ports inPort, outPort;
			switch (portInfo.conduitType)
			{
				case ConduitType.Gas:
					inPort = EntityCellVisualizer.Ports.GasIn;
					outPort = EntityCellVisualizer.Ports.GasOut;
					break;
				case ConduitType.Liquid:
					inPort = EntityCellVisualizer.Ports.LiquidIn;
					outPort = EntityCellVisualizer.Ports.LiquidOut;
					break;
				case ConduitType.Solid:
					inPort = EntityCellVisualizer.Ports.SolidIn;
					outPort = EntityCellVisualizer.Ports.SolidOut;
					break;
				default:
					return;
			}
			BuildingCellVisualizerResources resources = BuildingCellVisualizerResources.Instance();
			BuildingCellVisualizerResources.IOColours colours = portInfo.conduitType == ConduitType.Gas
				? resources.gasIOColours : resources.liquidIOColours;
			BuildingCellVisualizerResources.ConnectedDisconnectedColours tint = isSource ? colours.output : colours.input;
			IList ports = Traverse.Create(visualizer).Field("ports").GetValue() as IList;
			if (ports == null)
			{
				return;
			}
			foreach (object entry in ports)
			{
				Traverse t = Traverse.Create(entry);
				EntityCellVisualizer.Ports type = t.Field("type").GetValue<EntityCellVisualizer.Ports>();
				if ((type != inPort && type != outPort) || !t.Field("cellOffset").GetValue<CellOffset>().Equals(portInfo.offset))
				{
					continue;
				}
				t.Field("type").SetValue(isSource ? outPort : inPort);
				t.Field("connectedTint").SetValue((Color)tint.connected);
				t.Field("disconnectedTint").SetValue((Color)tint.disconnected);
				visualizer.addedPorts |= isSource ? outPort : inPort;
			}
		}
	}
}
