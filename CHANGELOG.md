# Changelog

Notable changes to this repository, newest first. All SDK repositories share one version
number per release; see [Compatibility](https://github.com/Salacious-Oni-Dev/oni-sdk-docs/blob/main/guides/compatibility.md).

## 0.1.0-alpha.2 (2026-10-12)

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

## 0.1.0-alpha.1 (2026-10-01)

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
