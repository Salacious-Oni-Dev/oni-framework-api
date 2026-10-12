# OniFramework.Library

*Oxygen Not Included: now with actual reasons for the oxygen to be not included.*

The part of the OniFramework API that does not need the SDK simulation library. A mod that
uses only these surfaces depends on this mod alone, and its players keep the game's own
SimDLL. OniFramework, the simulation half, is built on this library and depends on it too.

## What is in it

Building paint and paintable buildings, hover cards, building claims, data devices, the
element registry, the new-game flow (world select, starting loadouts, equipment and stores,
playstyles), rig blueprints and saves,
notification safety, conduit back-pressure, reversible conduit ports, and the turbine and
Stirling-cycle rules, the shader-bundle loader, full-screen world effects (`ScreenEffects`),
and the critter ledger and depth box (`CritterLedger`, `DepthBox`, with the `DepthBoxLook`
shader look from the `onilibrary-shaders` bundle beside the dll). Every type keeps the
`OniFramework` namespace.

## What it never does

It never loads, replaces or calls the SimDLL. Nothing in the assembly references it, and the
build fails if a source file names the simulation binding. Loading the library applies its
own Harmony attribute patches (the element registry) and nothing else.

## Using it

1. Reference `OniFramework.Library.dll` with Copy Local off (`<Private>false</Private>`).
   Never ship a copy inside your mod: the runtime loads one assembly per name.
2. Declare your floor once, from `UserMod2.OnLoad`:
   `OniFramework.LibraryVersion.Require(1, 3, "YourMod");`
   It logs and returns false on a version skew; it never throws.
3. List the library mod above your mod. If it is listed below a mod that needs it, it moves
   itself up, tells the player and restarts the game once.

Mods built against OniFramework before the split keep working: OniFramework forwards every
moved type to this library.

## Why not ILRepack or ILMerge it into your mod

Many ONI mods merge their helper libraries into their own DLL. Please don't do that with this
one. Install it as its own mod and depend on it.

- **The runtime loads one assembly per name.** If two mods each bundle `OniFramework.Library.dll`
  without internalizing it, the first copy loaded serves every mod. A mod built against a
  different copy can then fail with a `TypeLoadException` naming a type that plainly exists.
  The mod that crashes is the victim, not the cause.
- **Most of this library is shared, process-wide state, not stateless helpers.** If each mod
  carries its own internalized copy, it gets its own private registry, and the coordination
  between mods breaks:
  - building claims decide which mod owns a vanilla building, so a copy sees only its own
    mod's claims;
  - the element registry contributes to the game's one element table;
  - the shader loader must load each bundle exactly once (Unity throws on a second load of
    the same bundle);
  - the load-order repair keeps the library above the mods that use it.
- **Libraries that do support merging have cross-copy coordination built in.** PLib, for
  example, makes the newest copy across all mods serve everyone. This library has no such
  layer, so merging it gives you several independent copies that each believe they are the
  only one.

## Versions

`VERSION` holds MAJOR.MINOR. MINOR rises when the public surface gains something, MAJOR when
an existing surface changes shape. A floor `M.m` is met by the same MAJOR at a MINOR no lower
than `m`.

## License

MIT. See `LICENSE` and `NOTICE`.
