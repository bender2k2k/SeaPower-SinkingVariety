# Sinking Variety 0.4.2 for Sea Power

Source code: https://github.com/bender2k2k/SeaPower-SinkingVariety

Ships in Sea Power no longer all go down the same way. After the killing blow a ship settles slowly as the water spreads through her, then loses her stability and goes down on her side, capsizes and floats keel-up for a while, sinks bow first or stern first with the other end high in the air, or, with the optional module, **breaks in two**: at once after a magazine explosion, or late, when she is nearly gone.

Nothing is animated. The mod steers the game's own buoyancy physics (10 points: 5 sections, port and starboard) with asymmetric flooding, a shifted centre of mass and a limited steering torque, so every sinking is a little different and works with every ship, including those added by other mods.

## Files

| File | Contents | Required |
|---|---|---|
| `SinkingVariety.dll` | Settling and the endings: even keel, list, capsize, bow first, stern first | yes |
| `SinkingVariety.BreakInTwo.dll` | Breaking in two | no |

**To play without the break in two**, leave out `SinkingVariety.BreakInTwo.dll`, or set `Enabled = false` in its configuration file.

## Requirements

- **Anchor Chain** and its **preloader** (which includes BepInEx 5).
  - Anchor Chain on the Steam Workshop: https://steamcommunity.com/sharedfiles/filedetails/?id=3380210757
  - Installation guide (preloader + Workshop item): https://seapower-modders.github.io/AnchorChain/install-anchor-chain.html
  - Preloader download (`ACPreloader.zip`, Releases section): https://github.com/SeaPower-Modders/AnchorChain
- Built against Sea Power 0.9.2.

## Installation

**Steam Workshop (recommended):** subscribe, enable the mod in the in-game Mods menu, place it **below Anchor Chain** in the load order, then **close and restart the game**. Applying a mod change in the menu only reloads the scene; code mods are loaded when the game starts.

**Manual:** copy the DLLs into `Sea Power\BepInEx\plugins\SinkingVariety\`. Keep only one copy (manual or Workshop).

On first start the configuration files are created, with every option commented:

- `BepInEx\config\com.silvio.seapower.sinkingvariety.cfg` (base plugin)
- `BepInEx\config\com.silvio.seapower.sinkingvariety.breakintwo.cfg` (break in two module)

## How ships sink in the base game

- **Destroyed:** a critical hit, a broken hull structure or a hull wrecked below 10% integrity "kills" the ship with the kill explosion.
- **Sinking:** after a critical hit she starts sinking at once. Otherwise she stays afloat until the flooding passes 40%, she trims past 8° or lists past 70°, while the game spreads the water between neighbouring compartments.
- Either way she then goes down on an even keel.

## How ships sink with Sinking Variety

Nothing is changed before the killing blow. From then on:

1. **The killing blow.** When the game declares a ship destroyed, she starts sinking at once (`[Settling] SinkAtKillingBlow`). The ending is chosen now, from the damage she has at this moment.
2. **Settling** (`[Settling]`). She settles slowly and almost level as the water spreads through her: her list and trim ease to a few degrees (at most ±8° and ±5°) and she sinks until her deck is nearly awash (`Depth`, 5% of her length). This takes about 1-2 minutes for a 120 m ship, proportionally longer for bigger ships (`TimeScale`), and less if she was already heavily flooded. It is skipped if she is already listing past 45°, trimmed past 20° or capsized, and for an immediate break.
3. **The ending.** She has lost her stability: the chosen ending plays out, a little faster than it would from an intact ship.

### The endings

| Ending | What happens |
|---|---|
| Even keel | As in the base game |
| List | She rolls onto her side (70-100°), lies there for a while, then goes |
| Capsize | She turns turtle, floats keel-up for a while, then sinks by one end |
| Bow first / Stern first | One end goes under, the other rises to 50-80° ("Titanic"), then she slides down |
| Breaks in two | See below (module) |

### How the ending is chosen

If the module is installed, it first decides whether the ship breaks in two (see below). Otherwise the ending is drawn from the weights in `[Weights]` (even keel 1, list 3, capsize 2, bow 3, stern 2.5), adjusted when `UseDamageForChoice = true`:

- where the water is: on one side → list or capsize; at one end → she sinks by that end. When the flooding is clearly at one end (or on one side) the other endings become rare;
- her list and trim at the killing blow;
- her size: small ships capsize readily, ships over 25,000 t almost never do (and list a little more often).

Examples, for a ship on an even keel at the killing blow:

| Situation | Even keel | List | Capsize | Bow | Stern |
|---|---|---|---|---|---|
| Even flooding, 3,000 t | 12% | 25% | 17% | 25% | 21% |
| Even flooding, 1,000 t | 11% | 23% | 24% | 23% | 19% |
| Even flooding, 40,000 t | 14% | 35% | 2% | 27% | 23% |
| Water on one side, 3,000 t | 3% | 54% | 29% | 8% | 7% |
| Water on one side, 40,000 t | 3% | 78% | 3% | 9% | 7% |
| Water at the bow, 3,000 t | 2% | 2% | 2% | 91% | 4% |

With Seapower Multiplayer installed the random draws are fixed per unit, so host and client see the same ending.

## Breaking in two (module)

The module records every hit a ship takes: the weapon, whether it exploded underwater and where along the hull. Ships between 500 t and 100,000 t can break (`MinDisplacement`, `MaxDisplacement`). The chance depends on the **cause** of the sinking (`[Probabilities]`), and so does the moment (`[Timing]`):

| Cause | Chance | When | Options |
|---|---|---|---|
| Magazine or other internal explosion (also when it breaks her structure) | 75% | at once | `MagazineExplosion`, `ImmediateMagazineExplosion` (1.0) |
| Critical underwater hit (torpedo, mine, depth charge) that kills her outright | 80% | at once 30%, otherwise late | `TorpedoCritical`, `ImmediateUnderwaterCritical` (0.3) |
| Structural strength exhausted by underwater weapons | 70% | late | `KeelBrokenUnderwater` |
| Internal explosion in the last 3 minutes, then flooding | 40% | late | `RecentInternalExplosion` |
| Structural strength exhausted by missiles, bombs, shells | 35% | late | `KeelBrokenOther` |
| Critical missile, bomb or shell hit | 25% | late | `CriticalOther` |
| Progressive flooding only | 2.5-7.5% (more with water amidships) | late | `ProgressiveFlooding` |
| Rammed amidships, with **Ramming & Collisions** (its `[BreakInTwo]` options) | up to 95% | at once, torn apart | in that mod's configuration |

"Critical hit" is the game's own instant kill by a single hit. "Structural strength" is a value the game keeps for every ship and wears down hit after hit; torpedoes wear it down 3.5 times faster than other weapons.

- **At once** (Hood, Invincible): no settling; she snaps at the blow and both halves go fast.
- **Late**: the hull gives way at the end of the settling, when she is nearly gone. A few seconds before, explosions and fire break out at the fracture.
- She breaks **where the decisive hit landed**, give or take 3% of her length and never more than 30% from amidships, with a ragged fracture (`RaggedEdge`).
- **Torn apart** (0.4.1, a ship cut in two by a ram): she breaks at the moment of impact, with no settling, but there is no explosion. Spray, debris and bubbles at the torn ends, a moderate fire on one of them, then oil on the water. The halves sink at the normal pace; the stern section plunges half as often and floats on 2.5 times as often.
- Any other break is a catastrophe: the main explosion with a camera shake, a column of water and debris, fires on both broken ends, a chain of 2-4 secondary explosions along the fracture, burning fuel and oil on the sea, and the two halves jerking apart with their broken ends down (`Effects`).

### The two halves

The original ship becomes the **stern section** and keeps the game's physics. The **bow section** is a new object with a copy of everything forward of the break and simplified buoyancy; it keeps the ship's way for a few seconds, then loses it, faster as she tilts. Each half chooses **its own fate**:

| Fate | Stern | Bow |
|---|---|---|
| Rises: broken end down, the other end 50-80° in the air (the two halves form a V) | 40 | 40 |
| Quick plunge | 20 | 15 |
| Capsizes and floats keel-up, then goes | 15 | 20 |
| Rolls onto her side | 10 | 10 |
| Stays afloat for a long time (3-7 min for a 120 m ship), then goes | 15 | 15 |

- A half already full of water tends to go at once (plunge up to ×4) and hardly ever floats on; a dry one may float for a long time.
- A catastrophic (immediate) break favours the quick plunge (×2) and the "tombstone" (×1.5); floating on becomes rare.
- A ship already down by the head sends her bow section down bow first three times as often, as Titanic did.
- Stern sections of ships over 25,000 t rarely capsize.

So the stern may vanish while the bow floats on, or the other way round.

- Both broken ends are closed by a dark surface (`DarkSectionCaps`).
- Ship meshes that are not CPU-readable are read back from the GPU. If nothing can be split, the ship sinks bow first instead.
- Hulls deformed by **Euromod Hull Damage** are split in their dented pose.

## Wrecks that stay afloat (0.4.2)

A unit can declare in its own ini that it never sinks but floats on, waterlogged:

```
[SinkingVariety]
Fate=Awash            ; scenario 7
AwashDepth=1.4        ; metres below the waterline when she settles
AwashBreakChance=0.25 ; share of her breaks that stay "awash" halves instead of sinking
```

She settles in T1 (40-90 s, scaled by size) to `AwashDepth` below the waterline with 4-14° of list and 1-5° of trim, and then stays afloat indefinitely (a vertical assist of up to 1.5 g keeps her there). Units without the section are not affected.

## Testing

1. Open a mission (or the Mission Editor) and select a surface ship.
2. **Ctrl+J** cycles the forced ending: Random, EvenKeel, List, Capsize, Bow, Stern, BreakInTwo (only with the module). The name is shown at the top left.
3. **Ctrl+K** kills the selected ship with that ending. Disabled in multiplayer.
4. Set `ShowOverlay = true` in `[Debug]` to see the actual and target roll and pitch.
5. Set the forced ending back to `Random` for normal play.

Press Ctrl+J and Ctrl+K without Shift or Alt. Ctrl+K kills the ship without a hit: with the module it uses the lowest break chance, and a forced break is always a late one. For quicker tests set `[Settling] TimeScale = 0.3`.

## Tuning

| Symptom | Option |
|---|---|
| Settling too long or too short / too deep | `TimeScale`, `Depth` in `[Settling]`; `Enabled = false` for the 0.3 behaviour |
| Destroyed ships should stay afloat as in the base game until the flooding sinks them | `SinkAtKillingBlow = false` in `[Settling]` |
| A ship stops halfway through a roll | raise `MaxAssistAccel` (default 1.5) |
| Ships go under too soon / stay afloat too long in each attitude | `FloatAssist` (0 = game physics only) and `HoldTimeScale` in `[Spectacle]` |
| Final plunge too slow or too fast | `FinalPlungePull` in `[Spectacle]` |
| Bow or stern not high enough | `PlungeAngleMin` / `PlungeAngleMax` (default 50-80°) |
| Stern section of a broken ship too high or too low | `BrokenSternDepth` in `[Spectacle]` |
| Movement looks too "guided" | lower `AssistStrength` (0.5) |
| Endings too fast or too slow | `TimeScale` in `[Tuning]` |
| More or less variety | `[Weights]`; `UseDamageForChoice = false` uses the weights only |
| Ships break too often, too rarely, too soon | `[Probabilities]` and `[Timing]` in the module's file |
| The halves separate too much or too little | `SeparationSpeed`, `AftSpeedLoss` in the module's file |

## Compatibility

- **Alternative Damage Model**: Sinking Variety runs after it; flooding is read as ADM modifies it.
- **Euromod Hull Damage** (Anchorchain Expansion Pack): compatible.
- **Seapower Multiplayer**: on clients the sinking only starts when the host orders it. The random draws are the same on every PC; the cause of sinking is reconstructed from the hits each PC sees and the bow section is simulated by each PC on its own, so rarely the two players may see slightly different endings.
- Submarines, life rafts, mines and decorative objects are not affected.
- Saves are not changed. A ship that was already sinking when the game was loaded sinks as in the base game, and a bow section is not saved.

## Known limitations

- The bow section has no colliders: it does not collide with other ships. It does stop on the seabed.
- Moving parts of the bow section (radars, turrets) stay where they were at the moment of the break.

## Diagnostics

The mod writes its own log to `BepInEx\SinkingVariety.log`, cleared at every game start: for each ship the ending chosen and why (flooding, list, trim, displacement, break chance and cause, e.g. "break chance 80% (critical underwater hit: Mk 48)"), the settling, the fate of each half and any errors. Please attach it to bug reports.

## Version history

- **0.4.2**: "awash" ending declared by a unit (Fate=Awash), for wooden ships that flood but do not sink.
- **0.4.1**: "torn apart" break for ships rammed amidships: at once but without explosion, normal times, a stern more likely to float on. Asked by other mods through `SinkingApi.BreakIsRamFor` (API 6), e.g. Ramming & Collisions.
- **0.4.0**: after the killing blow ships settle slowly and almost level before rolling over, plunging or breaking; destroyed ships start sinking at once. Late breaks, immediate ones for magazine explosions (and some critical underwater hits); a more violent break; each half chooses its own fate; the bow section loses its way within seconds. Built for Sea Power 0.9.2.
- **0.3.4**: the stern section of a broken ship no longer rides high (`BrokenSternDepth`).
- **0.3.3**: flooding at one end (or on one side) dominates the choice; flooding read as modified by Alternative Damage Model.
- **0.3.2**: first public release.
