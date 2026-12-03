# Changelog

Notable changes to this repository, newest first. All SDK repositories share one version
number per release; see [Compatibility](https://github.com/Salacious-Oni-Dev/oni-sdk-docs/blob/main/guides/compatibility.md).

## 0.1.0-beta.1

Oxygen Not Included: now with actual reasons for the oxygen to be not included.

API level 0.3, library version 1.4. The game target is U60, build 764025, Spaced Out. Nothing
public is removed. Two public constants change value (below); every other Alpha 2 surface is
unchanged.

- **Two constants change value.** A `const` is compiled into the mod that reads it, so a mod
  built against Alpha 2 keeps the old value until it is rebuilt against this release.
  - `DissolvedCargo.MaxPayloads` is 16, up from 8.
  - `PhaseVessel.PhaseChangeRatePerSecond` is 0.2, up from 0.1. This is Stationeers' own rate.
    `PhaseVessel.PhaseChangeLowBoundMoles` and `PhaseVessel.PhaseLowBoundKg` add Stationeers'
    small-amount rule, which replaces the 10 g remainder floor. The simulation library shipped
    with this release does not yet apply the small-amount rule or compound the rate to the
    caller's step itself; a later release does. The `PhaseVessel` documentation says which
    members this affects.
- New in the framework:
  - `Chemistry`: species, a reaction table and an executor that runs a reaction on masses the
    caller holds. A reaction row holds reactants and products per kilogram of extent, so it is
    mass-balanced by construction; its heat comes from the species' enthalpies of formation.
    With `ChemSpecies`, `ChemReaction`, `ChemTerm`, `ChemMoles`, `ChemComponent`, `ChemMass`,
    `ChemApplyResult`, `ChemistryCounters`, `ChemResult`, `ChemReactionKind` and `ChemPhClass`.
  - `PlanetaryEnvironment`: give a world an environment and read it back: how cold its sky is,
    how much sun reaches the ground, and what its surface atmosphere is held at
    (`WorldEnvironment`). `PlanetProfile` shapes a planet's day-night temperature, after
    Stationeers' temperature curve.
  - `SunPath`: a sun that rises, crosses and sets on a planet's own schedule, and reaches the
    light that solar panels and plants read. `PlanetOrbit` holds the colony's latitude, the
    axial tilt and the year; `SunState` is the sun at one instant. `SunPathOverlay` and
    `SunLightClass` paint the direct beam over the active world, for debugging.
  - `OniFramework.Logistics`, Spaced Out only: trading partners on the cluster map, and
    exchanges made by bound rockets that fly to them. Barter is by fixed-ratio rows, with no
    currency. Cargo carries its temperature and germs, and every ledger counts its mass, so
    matter is moved, never created. Entry point `LogisticsSystem`; partners in `LogisticsNodes`,
    `ILedgerPartner`, `LedgerPartner`, `PartnerProfile`, `PartnerKind`,
    `LogisticsPartnerEntity` and `LogisticsPartnerEntityConfig`; home pads in
    `LogisticsEndpoints`, `EndpointProfile` and `EndpointState`; exchanges in `Exchanges`,
    `Exchange`, `ExchangeRequest`, `ExchangeContext`, `ExchangeResult`, `ExchangeState`,
    `StandingExchange` and `RocketCarrier`; pricing in `BarterTable`, `BarterRow`,
    `IPricePolicy`, `BarterPricePolicy`, `Quote` and `RejectCodes`; cargo in `CargoKey`,
    `CargoLine`, `LedgerInventory` and `LedgerCounters`; saved state in `LogisticsSaveState`.
  - `DuplicantNeeds`: a mod adds a duplicant need the way the game has Calories: an amount that
    drains, a low band and a zero band with their effects, and buildings where a personal-needs
    chore refills it. With `DuplicantNeed`, `DuplicantNeedMonitor`, `DuplicantNeedSource`,
    `DuplicantNeedSourceWorkable` and `DuplicantNeedSupply`.
  - `SimTick`: the 200 ms sim tick and the generator tick as events, so mods share one patch on
    each. `ElementChokepoints`: every substance add (geysers, vents, buildings) and every
    duplicant breath as events, which a mod can observe or take over (`SubstanceAdd`).
  - `Codex`: the in-game encyclopedia for any mod: categories, pages, simulation systems and
    the conversions between elements, with `CodexCategoryInfo`, `CodexPageInfo`, `CodexSection`,
    `CodexSystemInfo`, `CodexConversionInfo`, `CodexEntryAdditionInfo` and `CodexAmount`.
    `Localisation` translates a mod's strings through the game's own pipeline. `ModSprites`
    registers a mod's own images as game sprites, by id.
  - The Project Navigator: a window, opened from the pause menu, that shows the periodic table
    and every substance the running game has, each with a card (`Navigator`, `NavigatorScreen`,
    `NavigatorStrings.NAVIGATOR`). Its model is `Catalog`, with `CatalogSubstance`,
    `CatalogTile`, `CatalogChain`, `CatalogLink`, `CatalogPlanned` and `CatalogStatus`. Its data
    files ship in `OniFramework/navigator/`, and the build copies them into the mod folder.
    `ONI_NAVIGATOR_DATA` names another folder of the same files.
  - kanim2 in the game (`OniFramework.Kanim2`): `Kanim2Loader` loads kanim2 text files as
    ordinary mod kanims, and is off until a mod turns it on. `Kanim2Params` sets a file's named
    parameters on an entity. `AnimDrive` keeps an anim's time on the sim's sub-tick instead of
    on render frames, and `Kanim2Events` with `Kanim2FrameEvent` fire the anim's frame events
    on that tick.
  - `RunRecorder` records a test run to disk as a frame sequence for a video encoder.
- New in the library:
  - The kanim2 format (`OniFramework.Kanim2`): a kanim as a text file, YAML or JSON, with one
    schema. The document model is `Kanim2File`, `Kanim2Anim`, `Kanim2Frame`, `Kanim2Element`,
    `Kanim2Event`, `Kanim2Payload`, `Kanim2Symbol`, `Kanim2SymbolFrame`, `Kanim2NameEntry` and
    `Kanim2RootCompat`. `Kanim2Node`, `Kanim2Text` and `Kanim2Float` read and write the text;
    `Kanim2Schema`, `Kanim2Validator` and `Kanim2Diagnostic` check it. `Kanim2Param`,
    `Kanim2Bind`, `Kanim2Bindings` and `Kanim2RampPoint` describe parameters and what they drive.
    `Kanim2Convert` converts a game kanim to kanim2 and back, `KanimBytes` reads and writes a
    kanim's two `.bytes` files byte for byte, and `Kanim2Edit` writes an edit back into the
    document. `Kanim2Image` and `Kanim2Png` read and write PNGs in plain C#. `Kanim2Pack`,
    `IKanim2PixelOps` and `Kanim2Region` pack symbol frames into atlas pages.
    `Kanim2Placeholder` stands in for a file a loader had to skip, so no def holds a null anim.
  - `PatchTable`: one declared table of every patch a mod applies, and one applier, with
    `PatchRecord`, `PatchKind` and `PatchFlags`. Its engine is Harmony 3. The library bundles
    `OniFramework.Library/harmony3/OniFramework.Harmony3.dll`, a Harmony 3.0.0-rc.4 build
    renamed so it loads beside the game's own Harmony, with one IL fix, under MIT
    (`LICENSE.Harmony` is beside it). `tools/harmony3-rename/` rebuilds it. Mods never reference
    it: they keep the game's Harmony attributes and call `PatchTable`.
  - `GameEvents` and `BuildingConfigEvents`: the game's lifecycle points and a building's config
    steps as events, so mods share one patch on each instead of each patching the same method.
  - `PromptGate`: every prompt the game raises passes one of three points, where rules a mod
    registers can answer it. With `PromptRule`, `PromptDescriptor`, `PromptKind` and
    `PromptVerdict`.
  - `OverlayRegistry` with `OverlaySpec` adds an overlay: its mode, its button and its legend
    entry. `SideScreens` adds a side screen to the details panel.
  - `BuildingSettings` sets, by name, the settings of a building that a template cannot carry.
    `PrefabAliases` makes a building prefab that is another prefab under a new id, with a
    different recipe. `IHeldMixture` is a building that holds a gas mixture in a real volume.
  - Worlds: `BarrenWorlds` with `BarrenWorldRules` makes a world with nothing living or built on
    it. `PlanetSurfaces`, `SurfaceProfile` and `SurfaceMaterial` shape a planet's surface and
    where a colony lands on it. `LandedRockets`, `LandedRocketSpec` and `RocketModuleSpec` put a
    craft on a world's ground before the first duplicants arrive. `NewGameAutopilot` starts a
    new game by itself, for testing worldgen and a colony's opening state.
  - `RocketInteriors`: one interior world per craft and one deck per rocket module, with
    `RocketDeckLayout`, `DeckSpec`, `DeckInfo`, `DeckFixture`, `DeckKind`, `InteriorZone` and
    `ITankContentsSource`.
  - The building studio's runtime (`OniFramework.Studio`), in the library so a building made in
    the studio and exported to its own mod loads and runs: `StudioHooks`; building logic as a
    flow chart in `LogicGraph`, `LogicGraphRunner`, `LogicGraphFiles` and `LogicGraphPerf`; and
    base-game buildings with a studio kanim in `KanimClones`, `KanimCloneLoop`,
    `KanimBuildData`, `KanimPorts` and `CloneTune`. A copied building keeps its looped banks
    looping (`CloneLoopRule`), and its fill meter glides to each new level instead of
    snapping (`KanimCloneMeterGlide`, `MeterGlideRule`).
- Fixed: `OverlayTextureCache` skipped nothing on game builds from 761015, where the four
  property-texture callbacks it caches became lambdas held in fields. It now recognises each
  pass by the callback's method, and its verify mode compares every strip again.

## 0.1.0-alpha.2

Oxygen Not Included: now with actual reasons for the oxygen to be not included.

API level 0.2. Every Alpha 1 surface is unchanged; this release only adds.

- **The framework is now two mods.** `OniFramework.Library` (library version 1.3, its own folder,
  `OniFramework.Library.dll`) holds the surfaces that do not need the SDK simulation library:
  building paint, hover cards, building claims, data devices, the element registry, rig
  blueprints and saves, the turbine and Stirling-cycle rules, the shader-bundle loader and the
  others marked *(library)* in the README. Any mod can take the library without the SimDLL; its
  players keep the game's own. `OniFramework` is the simulation half and is built on the library.
  Every moved type keeps its name and the `OniFramework` namespace, and `OniFramework.dll`
  forwards each one to the library, so a mod built against Alpha 1 runs unrebuilt.
  `LibraryVersion.Require` checks the library's version the way `FrameworkVersion.Require` checks
  the framework's. The library moves itself above any mod that needs it, as the framework does.
  For Alpha 2 it lives in this repository; after Alpha 2 it gets its own repository and its own
  release cadence.
- New in the library: `ScreenEffects`, full-screen effect passes on the game camera that cost
  nothing while idle; `CritterLedger`, a building that holds live critters without running their
  brains; `DepthBox` and `DepthBoxLook`, a room drawn behind the 2D plane with parallax, with its
  shader in the `onilibrary-shaders` bundle that ships beside the dll; and `Playstyle` with
  `PlaystyleRegistry`, a mod's own card on the game-mode screen, with the world-select and
  starting-loadout screens it uses.
- `Combustion`: burn a fuel by its composition, as plain arithmetic (`Burn`) or in the world
  (`BurnAt`, drawing oxygen from the cells around it). Products, soot and heat all land
  somewhere, so mass and energy close. `ElementRegistry.RegisterSolid` adds new solid elements.
  - The smoke system came from an idea by Kaz.
- `Ignition`: gas fires. A cell of fuel gas with enough oxidiser ignites, premixed cells flash,
  burning cells spark their neighbours, and fuel that does not burn goes back to the nearest gas
  cell. A fire drowns in liquid and boils off its own condensate. A burn's hot exhaust mixes into
  the air around it.
- Fire visuals (`Fires`, `FireVisuals`, `FireLights`, `SmokeHaze`): gas and solid fires draw as
  flames with light, crackle and sparks, coloured from deep orange to yellow-white by
  temperature. Every fire gives off visible smoke, and a smoky burn more. Smoke stops at the
  ceiling of the space it rises in and rolls along its underside to the wall. Airborne
  particulate draws as haze. `ShaderBundles` loads shader bundles for any mod.
- `Particulate`: airborne particulate (smoke) that rides the gas and settles out of it onto
  surfaces at a half-life a mod sets (`SetHalfLife`).
- `MultiDisease` and `Odour`: several diseases per cell, and odour that is emitted, read and
  fades at a rate a mod sets.
- `Hydrostatics`: liquid depth pressure, switched on and tuned by a mod, a cell's pressure
  reading, and a pressure gate for liquid vents.
- `FallingLiquidExchange`: falling liquid trades heat with the gas it falls through, and can boil
  away or freeze in flight, without taking more heat than the gas holds.
- Steam and other vapours in a room's gas mixture condense once their partial pressure passes
  saturation, and fall as liquid. `MixturePhase` reads the counts. New on `GasMixtureFacade`:
  `ModifyCellEnergy`, `TryGetTemperature` and `TryGetRelativeHumidity`.
- Rooms: `CustomRoomTypes`, `AtmosphereConstraints` and `GasMixtureFacade.PromoteRoomAndAbsorb`,
  so a mod can add a room type with rules about its air.
- `BuildingClaims`: a mod can claim a game building it rebuilds, and other mods' patches to that
  building are set aside at load, with one log line for each. Two mods that each rebuild the same
  building no longer both run.
- `DataDevices`: a registry that describes which values of a building a programmable-automation
  mod may read and write, by logic-type name, without referencing that mod. Mod 1's Active
  Vent registers its mode and setpoints, and Mod 5 (Automation / IC10, new in Alpha 2 in
  oni-flagship-mods) reads and writes them from a chip.
- `DissolvedCargo.RegisterPayload`: any liquid-borne cell property a mod registers (a dissolved
  sugar, for example) travels with its liquid through pumps, pipes, storage and bottles, and is
  saved with them, as dissolved gas already does. The mod says where the payload goes when its
  liquid is gone. Counters report how much each payload carried, released and fell short, and a
  consumer can read and take one payload lane (`Lane`, `TakeLane`). With no payload registered,
  nothing changes. Saves from before load with no payload.
- Pipe lines kept level by a mod now hold one temperature per line. A gas line carrying several
  gases is held as one mixture along its length, at one temperature. A liquid line carrying two
  elements, or a gas line carrying more gases than it has tiles, goes back to the game's own pipe
  flow until it carries one. Germs travel with the mass, merged by the game's own rule where two
  diseases meet, and a line whose tank or pump is gone returns to the game's flow by itself.
  `GasMixtureFacade.AddToGasRun` and `RemoveFromGasRun` put a `GasParcel` into such a gas line and
  take one out, each gas in proportion. Counters report each case (`ManagedLeaseSeconds`,
  `MixedNetworkReleases`, `MixedRunsLevelled`, `DiseaseMerges`, `ManagedLeasesExpired`,
  `ForeignPolicyCellsSkipped`).
- A liquid line boils only until the space above the liquid is saturated.
  `MaterialPropertyRegistry.TryGetSaturationPressureClampedPa` reads an element's saturation
  pressure, and `PipeMatterFacade.BoilWithheldBySaturationKg` reports the mass the cap held back.
- `PipeMatterFacade.ExchangeHeatWithNetwork`: a device's body trades heat with the pipe line it is
  plumbed to, by a chosen fraction of the gap between them, with no energy lost
  (`DeviceNetworkHeatExchangedJ`).
- `ReversibleConduitPort`: a building pipe port that switches between input and output while the
  game runs (`SetSource`, `IsSource`, `RoleChanged`). The line's flow reverses with it, the
  overlay icon follows, and the role is saved.
- `PipeFlowField`: the direction of flow on every pipe tile and the traffic through each building
  port, for overlays and for mods that need to know which way a line is moving. A mod's own moves
  through a port can be counted at that port (`AttributeTo`).
- `GeneratorEnthalpy.TryReadFuel` reads a fuel at its stored temperature.
- `Determinism.Digest`: a per-frame digest of the world's state, for finding the first frame
  where two runs differ. It is for testing, not for play: it is slow.
- `DemoNarrator.FocusCameraToFit` frames a set of cells on screen.
- New `SimTunable` rows: liquid depth pressure (`HydrostaticsEnabled` and the `Hydro` rows),
  `MixtureCondensation`, `MixtureDropMinKg`, `GasThermalModel`, `MixtureConduction`,
  `RoomStirRate` and its two stir rows, and `FlowKeepInflow`.
- Water's vapour pressure curve is refitted so that water boils at 373.15 K at one atmosphere.
- Fix to the game's own behaviour, on for every game with the framework: a bottle or canister
  emptier that is placed or loaded already holding something starts emptying it, instead of
  waiting for another delivery. `EmptierSpawnNudge.Nudged` counts the emptiers it started.
- Fixed: every liquid pipe line read "Critical Vaporization" in its tooltip.
- Fixed: bubbles too small to release are held for the next bubble instead of lost; pipe matter
  that freezes onto the same solid counts as formed.
- Fixed: `BlueprintBuilder`'s mixture fill converts every gas in a mixture and never fills a cell
  with more than it holds; it could create mass before.
- `DemoRig.HideVanillaHud` also hides the colony diagnostics and pinned resources.
- `mod_info.yaml` no longer uses the deprecated `supportedContent` key, so the game logs no
  warning for it.
- `SimExtSelfTest` covers the new surfaces.

## 0.1.0-alpha.1

First public release.

- The `OniFramework` mod, API level 0.1. It adds no gameplay; each surface is switched on by
  the mod that uses it.
- Carries the SDK's simulation library and, if the player accepts when the main menu asks,
  puts it in place each time the game starts and puts the game's own back at quit. It checks
  the game build and the library's SHA-256 first, and leaves alone a library installed with
  the release zip's installer or by hand.
- Replaces the game's build watermark with one line naming the simulation library in use (the
  first characters of its file's SHA-256, and its version), the framework's version and the
  game build. A launch with `--stamp-release=<label>` shows that label in place of the
  versions and the hash, for recordings.
- `FrameworkVersion` and `SimVersion`, so a mod can check the API level it needs and whether
  the replacement simulation library is installed.
- Surfaces for gas mixtures, material properties, pipes, heat that is moved rather than
  deleted, dissolved gas and bubbles, the extension registries, the simulation's own tables
  (the frame's phases, the extension message table, the grid raycast, the frame profile and
  the energy ledger), checkpoints and
  building colour. The README lists the types in each area.
- `SimTunables`: read and set the simulation's tunable numbers, and a `sim-tunables.json` in
  the framework's folder to set them at load.
- `SimTunable.CellEnergyCarry`, the simulation's rounding carry for `ModifyCellEnergy`. Off
  unless a mod sets it.
- `EnergyLedgerFacade.Snapshot.CellEnergyCarriedKJ`, the energy the carries hold, and
  `HasCarryBucket`, which is false against a simulation library that does not publish it.
  `CellEnergyMsgKJ` is still what reached the grid, so a payment splits into that,
  `CellEnergyRefusedKJ` and the change in `CellEnergyCarriedKJ`.
- Keeps the mod load order working: when a mod that uses the framework is listed above it,
  the framework moves itself above that mod, explains it in a message, and restarts the game
  once.
- Test and demonstration tooling for mod authors: `RigHarness`, `BlueprintWorld`,
  `DemoNarrator`, `SimCorpus`, `SimExtSelfTest` and others.
- `DebugInspectorServer`, an HTTP debug server for development, which oni-sim-visualizer's
  `--attach` reads. Nothing starts it unless a mod calls it. It listens on every network
  interface with no authentication, so a mod should start it only behind an explicit opt-in,
  such as Mod 1's `--oni-debug-inspector` launch option.
- `build.ps1` builds the framework on Windows in PowerShell, without WSL or bash.
