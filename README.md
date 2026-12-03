# oni-framework-api

The managed API of the Oxygen Not Included simulation SDK. Mods call it instead of the
simulation library directly.

*Oxygen Not Included: now with actual reasons for the oxygen to be not included.*

It ships as two mods. **`OniFramework.Library`** (folder `OniFramework.Library/`, one assembly,
`OniFramework.Library.dll`) is the part that does not need the SDK's simulation library: a mod
that uses only its surfaces runs on the game's own SimDLL. **`OniFramework`** (folder
`OniFramework/`, `OniFramework.dll` and, in `native/`, the SDK's simulation library) is the
simulation half, built on the library. Neither adds gameplay, and every surface that changes game
behaviour is switched on by a call from the mod that wants it. By itself it does four things:
with the player's consent it puts the SDK library in place for each session, it keeps the mod
load order working (both under Installing), it replaces the game's build watermark with a line
naming the simulation library, API and game build in use, so a screenshot shows what ran, and it
fixes one game bug: a bottle or canister emptier that is placed or loaded already holding
something starts emptying it instead of waiting for another delivery.

This is one part of the SDK. The replacement simulation library is in
[oni-sim-replacement](https://github.com/Salacious-Oni-Dev/oni-sim-replacement), the example mods built on this
API are in [oni-flagship-mods](https://github.com/Salacious-Oni-Dev/oni-flagship-mods), and the guides that
cover the SDK as a whole are in [oni-sdk-docs](https://github.com/Salacious-Oni-Dev/oni-sdk-docs).

Mods built on the SDK need one of two framework mods, both in the
[oni-framework-api](https://github.com/Salacious-Oni-Dev/oni-framework-api) release: a mod that uses
the replacement simulation library needs `OniFramework` together with `OniFramework.Library`, which
it is built on; a mod that does not needs only `OniFramework.Library` 1.3 or later, and runs on the
game's own `SimDLL.dll`.

**Status: beta.** Interfaces can still change between releases.

## Beta 1 (current release)

Beta 1 (`0.1.0-beta.1`, API level 0.3, library version 1.4) targets U60, build 764025, Spaced
Out. It adds chemistry, planetary environments and a moving sun, planetary logistics, duplicant
needs, the codex for mods, the Project Navigator window and kanim2 to the framework. It adds the
kanim2 format, a declared patch table, shared game and building events, the prompt gate, overlay
and side-screen registries, barren worlds, landed rockets, rocket interiors and the building
studio's runtime to the library.

Nothing public is removed. Two public constants change value: `DissolvedCargo.MaxPayloads` (8 to
16) and `PhaseVessel.PhaseChangeRatePerSecond` (0.1 to 0.2). A constant is compiled into the mod
that reads it, so rebuild a mod against this release to get the new values. The
[changelog](CHANGELOG.md) has the details.

[Changelog](CHANGELOG.md) ·
[Release notes](https://github.com/Salacious-Oni-Dev/oni-framework-api/releases/tag/v0.1.0-beta.1) ·
[What comes next](https://github.com/Salacious-Oni-Dev/oni-sdk-docs/blob/main/NEXT-ALPHA.md)

## Alpha 2

Alpha 2 (`0.1.0-alpha.2`) is an earlier SDK release. See the changelog for repository history.

[Changelog](CHANGELOG.md) ·
[Release notes](https://github.com/Salacious-Oni-Dev/oni-framework-api/releases/tag/v0.1.0-alpha.2)

## What it provides

Types marked *(library)* live in `OniFramework.Library` and work on the game's own SimDLL. All
types keep the `OniFramework` namespace, whichever assembly they are in. Everything else needs the SDK's replacement `SimDLL.dll`. On the game's own library,
`SimVersion.IsCustom` is false and the extensions are absent. Calls that only send the
simulation a setting do nothing. Queries report that they are unavailable instead of returning a
value; each surface's documentation says how (false, -1, 0 or empty). The physical-calculation
helpers in `GasMixtureFacade` throw, because no substitute value would be correct. Check
`SimVersion.IsCustom` before relying on the replacement.

| area | types |
|---|---|
| versions and diagnostics | [`FrameworkVersion`](OniFramework/FrameworkVersion.cs), [`SimVersion`](OniFramework/SimVersion.cs), [`FrameworkLog`](OniFramework.Library/FrameworkLog.cs) *(library)*, [`BuildStamp`](OniFramework/BuildStamp.cs) |
| gas mixtures | [`GasMixtureFacade`](OniFramework/GasMixtureFacade.cs), [`AtmosphereFacade`](OniFramework/AtmosphereFacade.cs), [`SimRooms`](OniFramework/SimRooms.cs), [`SimGasSleeping`](OniFramework/SimGasSleeping.cs), [`MixturePhase`](OniFramework/MixturePhase.cs), [`Hydrostatics`](OniFramework/Hydrostatics.cs), [`FallingLiquidExchange`](OniFramework/FallingLiquidExchange.cs) |
| material properties | [`MaterialProperties`](OniFramework/MaterialProperties.cs), [`MaterialPropertyRegistry`](OniFramework/MaterialProperties.cs#L287), [`ElementRegistry`](OniFramework.Library/ElementRegistry.cs) *(library)* |
| pipes | [`PipeNetworkFacade`](OniFramework/PipeNetworkFacade.cs), [`PipeMatterFacade`](OniFramework/PipeMatterFacade.cs), [`ConduitNetworks`](OniFramework/ConduitNetworks.cs), [`SimConduitNetworks`](OniFramework/SimConduitNetworks.cs), [`ConduitBackpressure`](OniFramework.Library/ConduitBackpressure.cs) *(library)*, [`PipeHeatExchange`](OniFramework/PipeHeatExchange.cs), [`ReversibleConduitPort`](OniFramework.Library/ReversibleConduitPort.cs) *(library)*, [`PipeFlowField`](OniFramework/PipeFlowField.cs) |
| heat that is moved, not deleted | [`PowerHeat`](OniFramework/PowerHeat.cs), [`ExhaustHeat`](OniFramework/ExhaustHeat.cs), [`TurbineHeat`](OniFramework.Library/TurbineHeat.cs) *(library)*, [`ColdBreatherHeat`](OniFramework/ColdBreatherHeat.cs), [`GeneratorEnthalpy`](OniFramework/GeneratorEnthalpy.cs), [`ConversionEnthalpy`](OniFramework/ConversionEnthalpy.cs), [`Convection`](OniFramework/Convection.cs), [`Radiation`](OniFramework/Radiation.cs), [`ThermalMassBonus`](OniFramework/ThermalMassBonus.cs), [`ElementChunkFacade`](OniFramework/ElementChunkFacade.cs), [`PhaseVessel`](OniFramework/PhaseVessel.cs), [`StirlingCycleRule`](OniFramework.Library/StirlingCycleRule.cs) *(library)* |
| dissolved gas and bubbles | [`DissolvedGas`](OniFramework/DissolvedGas.cs), [`DissolvedCargo`](OniFramework/DissolvedCargo.cs), [`Solubility`](OniFramework/Solubility.cs), [`Effervescence`](OniFramework/Effervescence.cs), [`Bubbles`](OniFramework/Bubbles.cs), [`LiquidPayload`](OniFramework/LiquidPayload.cs), [`LiquidTint`](OniFramework/LiquidTint.cs) |
| fire and smoke | [`Combustion`](OniFramework/Combustion.cs), [`Ignition`](OniFramework/Ignition.cs), [`Fires`](OniFramework/Fires.cs), [`FireVisuals`](OniFramework/FireVisuals.cs), [`FireLook`](OniFramework/FireLights.cs), [`FireLights`](OniFramework/FireLights.cs), [`Particulate`](OniFramework/Particulate.cs), [`SmokeHaze`](OniFramework/SmokeHaze.cs), [`ShaderBundles`](OniFramework.Library/ShaderBundles.cs) *(library)* |
| germs and odour | [`MultiDisease`](OniFramework/MultiDisease.cs), [`Odour`](OniFramework/Odour.cs) |
| rooms | [`CustomRoomTypes`](OniFramework/CustomRoomTypes.cs), [`AtmosphereConstraints`](OniFramework/AtmosphereConstraints.cs) |
| buildings and other mods | [`BuildingClaims`](OniFramework.Library/BuildingClaims.cs) *(library)*, [`DataDevices`](OniFramework.Library/DataDevices.cs) *(library)*, [`EmptierSpawnNudge`](OniFramework.Library/EmptierSpawnNudge.cs) *(library)*, [`BuildingSettings`](OniFramework.Library/BuildingSettings.cs) *(library)*, [`PrefabAliases`](OniFramework.Library/PrefabAliases.cs) *(library)*, [`IHeldMixture`](OniFramework.Library/HeldMixture.cs) *(library)* |
| extension registries | [`SimExtCellProperties`](OniFramework/SimExtCellProperties.cs), [`SimExtElementAttributes`](OniFramework/SimExtElementAttributes.cs), [`SimExtEventStreams`](OniFramework/SimExtEventStreams.cs), [`SimFields`](OniFramework/SimFields.cs), [`SimExtRegistrar`](OniFramework/SimExtRegistrar.cs), [`SimExtFrame`](OniFramework/SimExtFrame.cs) |
| the simulation's own tables | [`SimExtPhases`](OniFramework/SimExtPhases.cs), [`SimExtMessages`](OniFramework/SimExtMessages.cs), [`SimRaycast`](OniFramework/SimRaycast.cs), [`SimProfile`](OniFramework/SimProfile.cs), [`EnergyLedgerFacade`](OniFramework/EnergyLedgerFacade.cs) |
| simulation tunables | [`SimTunables`](OniFramework/SimTunables.cs), [`SimTunable`](OniFramework.Library/SimTunable.cs) *(library)* (and `sim-tunables.json` in the framework's folder) |
| checkpoints | [`SimExtCellState`](OniFramework/SimExtCellState.cs), [`SimRandom`](OniFramework/SimRandom.cs), [`SimScheduling`](OniFramework/SimScheduling.cs), [`SimStableTicks`](OniFramework/SimStableTicks.cs), [`SimDiseaseGrowth`](OniFramework/SimDiseaseGrowth.cs), [`SimCellRadiation`](OniFramework/SimCellRadiation.cs), [`SimVisibilityState`](OniFramework/SimVisibilityState.cs), [`SimRegistryState`](OniFramework/SimRegistryState.cs) |
| building colour | [`BuildingPaint`](OniFramework.Library/BuildingPaint.cs) *(library)*, [`BuildingPaintAll`](OniFramework.Library/BuildingPaintAll.cs) *(library)*, [`PaintableBuilding`](OniFramework.Library/PaintableBuilding.cs) *(library)*, [`BuildingPaintSideScreen`](OniFramework.Library/BuildingPaintSideScreen.cs) *(library)* |
| new-game screens *(library)* | [`Playstyle`, `PlaystyleRegistry`](OniFramework.Library/Playstyle.cs), [`WorldSelectScreen`](OniFramework.Library/WorldSelectScreen.cs), [`StartingLoadout`](OniFramework.Library/StartingLoadout.cs), [`StartingLoadoutPanel`](OniFramework.Library/StartingLoadoutPanel.cs), [`StartingEquipment`](OniFramework.Library/StartingEquipment.cs), [`StartingStores`](OniFramework.Library/StartingStores.cs) |
| screen and depth effects *(library)* | [`ScreenEffects`](OniFramework.Library/ScreenEffects.cs), [`CritterLedger`](OniFramework.Library/CritterLedger.cs), [`DepthBox`](OniFramework.Library/DepthBox.cs), [`DepthBoxLook`](OniFramework.Library/DepthBoxLook.cs) (its shader is the `onilibrary-shaders` bundle beside the dll) |
| chemistry | [`Chemistry`, `ChemSpecies`, `ChemReaction`, `ChemTerm`, `ChemMoles`, `ChemComponent`, `ChemMass`, `ChemApplyResult`, `ChemistryCounters`, `ChemResult`, `ChemReactionKind`, `ChemPhClass`](OniFramework/Chemistry.cs) |
| planets and the sun | [`PlanetaryEnvironment`, `WorldEnvironment`, `PlanetProfile`](OniFramework/PlanetaryEnvironment.cs), [`SunPath`, `SunState`, `PlanetOrbit`](OniFramework/SunPath.cs), [`SunPathOverlay`, `SunLightClass`](OniFramework/SunPathOverlay.cs) |
| planetary logistics (`OniFramework.Logistics`, Spaced Out only) | [`LogisticsSystem`, `Exchanges`, `Exchange`, `ExchangeRequest`, `ExchangeContext`, `ExchangeResult`, `ExchangeState`, `StandingExchange`, `RocketCarrier`, `LogisticsSaveState`](OniFramework/LogisticsExchanges.cs), [`LogisticsNodes`, `LogisticsEndpoints`, `ILedgerPartner`, `LedgerPartner`, `PartnerProfile`, `PartnerKind`, `EndpointProfile`, `EndpointState`, `LogisticsPartnerEntity`, `LogisticsPartnerEntityConfig`](OniFramework/LogisticsNodes.cs), [`BarterTable`, `BarterRow`, `IPricePolicy`, `BarterPricePolicy`, `Quote`, `RejectCodes`, `CargoKey`, `CargoLine`, `LedgerInventory`, `LedgerCounters`](OniFramework/LogisticsLedger.cs) |
| duplicant needs | [`DuplicantNeeds`, `DuplicantNeed`, `DuplicantNeedMonitor`, `DuplicantNeedSource`, `DuplicantNeedSourceWorkable`, `DuplicantNeedSupply`](OniFramework/DuplicantNeeds.cs) |
| sim events | [`SimTick`](OniFramework/SimTick.cs), [`ElementChokepoints`, `SubstanceAdd`](OniFramework/ElementChokepoints.cs) |
| codex, strings and sprites | [`Codex`, `CodexCategoryInfo`, `CodexPageInfo`, `CodexSection`, `CodexSystemInfo`, `CodexConversionInfo`, `CodexEntryAdditionInfo`, `CodexAmount`](OniFramework/Codex.cs), [`Localisation`](OniFramework/Localisation.cs), [`ModSprites`](OniFramework/ModSprites.cs) |
| Project Navigator | [`Navigator`, `NavigatorStrings.NAVIGATOR`](OniFramework/Navigator.cs), [`NavigatorScreen`](OniFramework/NavigatorScreen.cs), [`Catalog`, `CatalogSubstance`, `CatalogTile`, `CatalogChain`, `CatalogLink`, `CatalogPlanned`, `CatalogStatus`](OniFramework/Catalog.cs) (its data files are in `OniFramework/navigator/`) |
| kanim2 in the game (`OniFramework.Kanim2`) | [`Kanim2Loader`](OniFramework/Kanim2Loader.cs), [`Kanim2Params`](OniFramework/Kanim2Params.cs), [`Kanim2Events`, `Kanim2FrameEvent`](OniFramework/Kanim2Events.cs), [`AnimDrive`](OniFramework/AnimDrive.cs) |
| kanim2 format (`OniFramework.Kanim2`) *(library)* | [`Kanim2File`, `Kanim2Anim`, `Kanim2Frame`, `Kanim2Element`, `Kanim2Event`, `Kanim2Payload`, `Kanim2Symbol`, `Kanim2SymbolFrame`, `Kanim2NameEntry`, `Kanim2RootCompat`, `Kanim2Schema`, `Kanim2Diagnostic`](OniFramework.Library/Kanim2/Kanim2Document.cs), [`Kanim2Node`, `Kanim2Text`, `Kanim2Float`](OniFramework.Library/Kanim2/Kanim2Text.cs), [`Kanim2Validator`](OniFramework.Library/Kanim2/Kanim2Validator.cs), [`Kanim2Param`, `Kanim2Bind`, `Kanim2Bindings`, `Kanim2RampPoint`](OniFramework.Library/Kanim2/Kanim2Bindings.cs), [`Kanim2Convert`, `Kanim2Png`](OniFramework.Library/Kanim2/Kanim2Convert.cs), [`KanimBytes`](OniFramework.Library/Kanim2/KanimBytes.cs), [`Kanim2Edit`](OniFramework.Library/Kanim2/Kanim2Edit.cs), [`Kanim2Image`](OniFramework.Library/Kanim2/Kanim2Image.cs), [`Kanim2Pack`](OniFramework.Library/Kanim2/Kanim2Pack.cs), [`IKanim2PixelOps`, `Kanim2Region`](OniFramework.Library/Kanim2/Kanim2PixelOps.cs), [`Kanim2Placeholder`](OniFramework.Library/Kanim2/Kanim2Placeholder.cs) |
| patches and shared events *(library)* | [`PatchTable`, `PatchRecord`, `PatchKind`, `PatchFlags`](OniFramework.Library/PatchTable.cs) (its engine, `OniFramework.Harmony3.dll`, is in `OniFramework.Library/harmony3/`), [`GameEvents`](OniFramework.Library/GameEvents.cs), [`BuildingConfigEvents`](OniFramework.Library/BuildingConfigEvents.cs), [`PromptGate`, `PromptRule`, `PromptDescriptor`, `PromptKind`, `PromptVerdict`](OniFramework.Library/PromptGate.cs) |
| overlays and side screens *(library)* | [`OverlayRegistry`, `OverlaySpec`](OniFramework.Library/OverlayRegistry.cs), [`SideScreens`](OniFramework.Library/SideScreens.cs) |
| worlds and rockets *(library)* | [`BarrenWorlds`, `BarrenWorldRules`](OniFramework.Library/BarrenWorld.cs), [`PlanetSurfaces`, `SurfaceProfile`, `SurfaceMaterial`](OniFramework.Library/PlanetSurface.cs), [`LandedRockets`, `LandedRocketSpec`, `RocketModuleSpec`](OniFramework.Library/LandedRocket.cs), [`RocketInteriors`, `RocketDeckLayout`, `DeckSpec`, `DeckInfo`, `DeckFixture`, `DeckKind`, `InteriorZone`, `ITankContentsSource`](OniFramework.Library/RocketInteriors.cs), [`NewGameAutopilot`](OniFramework.Library/NewGameAutopilot.cs) |
| building studio runtime (`OniFramework.Studio`) *(library)* | [`StudioHooks`](OniFramework.Library/Studio/StudioHooks.cs), [`LogicGraph`](OniFramework.Library/Studio/LogicGraph.cs), [`LogicGraphRunner`, `LogicGraphFiles`, `LogicGraphPerf`, `CloneTune`](OniFramework.Library/Studio/LogicGraphRun.cs), [`KanimClones`, `KanimCloneLoop`, `KanimBuildData`, `KanimPorts`](OniFramework.Library/Studio/StudioBuildings.cs) |
| library versions *(library)* | [`LibraryVersion`](OniFramework.Library/LibraryVersion.cs) |
| test and demonstration tooling | [`RigHarness`](OniFramework/RigHarness.cs), [`RigBlueprint`](OniFramework.Library/RigBlueprint.cs) *(library)*, [`BlueprintWorld`](OniFramework/BlueprintWorld.cs), [`BlueprintBuilder`](OniFramework/BlueprintBuilder.cs), [`DemoRig`](OniFramework/DemoRig.cs), [`DemoNarrator`](OniFramework/DemoNarrator.cs), [`RigDiagnostics`](OniFramework/RigDiagnostics.cs), [`SimCorpus`](OniFramework/SimCorpus.cs), [`SimExtSelfTest`](OniFramework/SimExtSelfTest.cs), [`DebugInspectorServer`](OniFramework/DebugInspectorServer.cs), [`DebugBulkRoutes`](OniFramework/DebugBulkRoutes.cs), [`Determinism`](OniFramework/Determinism.cs), [`RunRecorder`](OniFramework/RunRecorder.cs) |

Each type's XML documentation is its reference. The simulation behaviour behind each surface is
documented in [`oni-sim-replacement/docs`](https://github.com/Salacious-Oni-Dev/oni-sim-replacement/tree/main/docs).

`DebugInspectorServer` is development tooling. It listens on all network interfaces, with no
authentication, so that a WSL guest can reach a game on its Windows host. Start it only behind
an explicit opt-in, as Mod 1 does with the `--oni-debug-inspector` launch option, never by
default.

## Using it from a mod

A mod that needs only *(library)* types references `OniFramework.Library.dll` alone and
declares `OniFramework.LibraryVersion.Require(1, 3, "MyMod")` in `OnLoad`; its players need
the `OniFramework.Library` mod and not the simulation library. The library's own
[README](OniFramework.Library/README.md) covers it. A mod that uses the simulation references
both assemblies, the same way.

Reference `OniFramework.dll` with Copy Local off, and never ship a copy of it with your mod:

```xml
<Reference Include="OniFramework">
  <HintPath>path\to\OniFramework.dll</HintPath>
  <Private>false</Private>
</Reference>
```

The same goes for `OniFramework.Library.dll`. Mono loads one assembly per simple name. If two mods each ship a copy, whichever loads first is
the one every mod uses, and a mod built against the other copy fails with a
`TypeLoadException`.

Declare the API level you need in `OnLoad`:

```csharp
public override void OnLoad(Harmony harmony)
{
    base.OnLoad(harmony);
    if (!OniFramework.FrameworkVersion.Require(0, 2, "MyMod"))
        return;
    // ...
}
```

`Require` logs and returns false when the loaded framework is too old or has another major
version. It never throws. It also reports a second copy of the framework if one is loaded.

Mods built against an earlier OniFramework, when the library's types were still in
`OniFramework.dll`, keep working unrebuilt: `OniFramework.dll` forwards every moved type to
the library.

The SDK guide [Writing a mod](https://github.com/Salacious-Oni-Dev/oni-sdk-docs/blob/main/guides/mod-authors.md)
walks through this in order.

## Building

Requirements:
- the .NET SDK, version 6 or later
- bash
- an installed copy of the game

```sh
ONI_GAME=/path/to/OxygenNotIncluded ./build.sh
```

`ONI_GAME` is the game's folder, the one that contains `OxygenNotIncluded_Data`. The build
references the game's managed assemblies from there and never copies them into this repository.
The output is two mod folders: `OniFramework.Library/bin/Release/`, holding
`OniFramework.Library.dll`, `mod.yaml` and `mod_info.yaml`, and `OniFramework/bin/Release/`,
holding `OniFramework.dll`, `mod.yaml`, `mod_info.yaml` and the Project Navigator's data files in
`navigator/`. The library's folder also carries `OniFramework.Harmony3.dll` and `LICENSE.Harmony`
from `OniFramework.Library/harmony3/`. The build copies the navigator files from
`OniFramework/navigator/`; set `ONI_NAVIGATOR_DATA` to copy them from another folder. The renamed
Harmony build is rebuilt with `tools/harmony3-rename/`, not by `build.sh`. The two shader bundles,
`onilibrary-shaders` and `oniframework-shaders`, are not built by these scripts: they are built
with Unity 6000.3.5 from `OniFramework.Library/shaders/` and `OniFramework/shaders/`, and come
with the release zip. When a built simulation library is found, in `../oni-sim-replacement` or the
repository `ONI_SIM_REPO` names, the build also fills `native/` with it: `SimDLL.dll`, its
`SHA256SUMS`, `VERSION`, and the installer's `supported-builds.txt`. Without one the framework
builds as before and never touches the game's library.

### Building on Windows

`build.ps1` does what `build.sh` does, in Windows PowerShell, without WSL or bash: it stamps the
version, builds `OniFramework.Library\bin\Release\OniFramework.Library.dll` and
`OniFramework\bin\Release\OniFramework.dll`, and fills `native\` with the SDK
simulation library from a built `oni-sim-replacement` beside this repository.

#### Tools

Install these once, from PowerShell, then open a new PowerShell window so they are on `PATH`:

```powershell
winget install Microsoft.DotNet.SDK.8
winget install Git.Git                            # optional: puts the commit in the version stamp
```

To bundle the simulation library, build `oni-sim-replacement` first; its README lists the
compiler and Python it needs. Windows does not run PowerShell scripts by default: run
`Set-ExecutionPolicy -Scope CurrentUser RemoteSigned` once, or use
`powershell -ExecutionPolicy Bypass -File` as below.

#### Build

Clone both repositories into the same folder:

```powershell
git clone https://github.com/Salacious-Oni-Dev/oni-sim-replacement.git
git clone https://github.com/Salacious-Oni-Dev/oni-framework-api.git
$env:ONI_GAME = "C:\Program Files (x86)\Steam\steamapps\common\OxygenNotIncluded"
powershell -ExecutionPolicy Bypass -File oni-sim-replacement\sim\build.ps1
powershell -ExecutionPolicy Bypass -File oni-framework-api\build.ps1
```

`ONI_GAME` (or `-OniGame "<folder>"`) is the folder that contains `OxygenNotIncluded_Data`. Set
`$env:ONI_SIM_REPO` if `oni-sim-replacement` is somewhere else. Without a built library the
framework still builds, with a warning, and carries no `native\` folder.

A `SimDLL.dll` built with `build.ps1` is a development build (see the Windows section of
`oni-sim-replacement`'s README); releases bundle one built with `sim/build.sh`.

## Installing

From a [release](https://github.com/Salacious-Oni-Dev/oni-framework-api/releases), unpack
`OniFramework-<version>.zip` and copy its `OniFramework.Library` and `OniFramework` folders into
the game's local mods folder. From a build, copy the contents of `OniFramework.Library/bin/Release/`
into `Documents/Klei/OxygenNotIncluded/mods/Local/OniFramework.Library/` and the contents of
`OniFramework/bin/Release/` into `Documents/Klei/OxygenNotIncluded/mods/Local/OniFramework/`.
Either way, enable **OniFramework.Library** and **OniFramework** in the game's Mods screen. A
mod that needs only the library needs only **OniFramework.Library**.

The game loads mods in the order the Mods screen lists them, and a mod that uses OniFramework
cannot load if it comes first. Keep **OniFramework.Library** first, then **OniFramework**, above every mod that uses them; drag them up
the list if needed. A newly installed mod goes to the bottom, so installing the framework
together with mods that use it usually lists it below them. Both repair this themselves: when the library or the framework finds a mod that
uses it listed above it, it moves itself above that mod, shows a message, and restarts the game
once. After the restart a dialog on the main menu names the mods it moved.

**The simulation library.** When the framework carries one in `native/`, the first start shows a
dialog on the main menu that explains what it does and asks whether to use it. If the player
accepts, then at each start, before any world loads, the framework checks the game's own
`SimDLL.dll` against `supported-builds.txt`, renames it to `SimDLL.dll.vanilla`, copies the SDK
library in and checks its SHA-256, and writes `SimDLL.dll.oniframework` recording what it put
there. At quit it puts the game's own back. The answer is kept in `OniFramework-simdll.txt` in the
game's mods folder; deleting it asks again. The framework leaves the library alone on a game
build it does not support, when the release zip's installer or a manual copy installed it, and
off Windows. The guide to installing and removing the SDK is in `oni-sdk-docs`.

## Version

`VERSION` holds the API level as `MAJOR.MINOR`, and `OniFramework.Library/VERSION` the library's. MINOR goes up when the API gains a surface, and
MAJOR goes up when an existing one changes shape. `build.sh` appends the revision and commit.
That build version is not the SDK release; the release is the repository's tag.

## License

MIT, see `LICENSE`. `OniFramework.Library` carries its own copy of the same licence.

## Credits

Oxygen Not Included is developed and published by Klei Entertainment. This project is not
affiliated with or endorsed by Klei.
How this project follows Klei's modding guidelines, rule by rule: [COMPLIANCE](https://github.com/Salacious-Oni-Dev/oni-sdk-docs/blob/main/COMPLIANCE.md).

Development of this project uses AI coding assistants. All changes are reviewed, tested and
released by the maintainer.

The smoke system came from an idea by Kaz.
