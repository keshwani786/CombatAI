# 39 - The fighting line (formation-aware targeting and movement)

Status (Dec 24): built and passing off-game (69 regressions, exchange checks,
headless sim, mod build). NOT yet confirmed by the user in the sim or in game.

## Problem
Targeting and group movement ran independently: fighters chased a chosen enemy
regardless of the line, shoved teammates and ran between fighting pairs.

## User rules this implements
- Keep the approach; once forming up, fight in formation, shoulder to shoulder
  and abreast (not at a steep angle). No fixed points; the line may move.
- Distribute our line onto theirs BEFORE contact, so everyone gets someone in
  front of him. End-to-end is only right when sizes match.
- Prefer shifting with teammates over leaving the line; leave only when nothing
  is fightable from it, and do not chase.
- Never shove an agent or pass between a fighting pair.
- Any group may be joined; lone fighters join a friend instead of a lost duel.
- Keep threats in view; leave the line if the back is exposed.
- Baited/struck fighters give ground, neighbours ease back with them, bounded.
- Push and outnumber when the enemy formation dissolves.

## Code
- `CombatAI/ManagedBattleLine.cs` (engine-free, shared by mod and sim)
  - Line frame: forward = inverse-distance enemy bearing, squared to their front
    when it is clearly a line, smoothed 0.8/0.2 (Warband team direction).
  - Slots: left-to-right order kept; spread along the enemy front; surplus
    doubles up, then up to 2 wrap each end, the rest wait 1.4 m behind.
  - Depth: from their line at that point, smoothed with shoulder neighbours.
  - `Fit` (2 matched, 1 fightable from the line, -1 breaks it) drives targeting.
  - Modes: Line, Push, Backing, Exposed, Regroup.
  - `Keeper`: reaction lag, start/stop hysteresis, breathing standoff, decaying
    heading drift (Warband veer), per-agent desync.
- `ManagedGroupCoordination`: publishes `Order.Station`; `LineFit` also rejects
  routes through a fighting pair; `KeepClearOfFights` now also goes around
  bodies or waits.
- `ManagedSuggestCommit`: `LineFit`, `Exposed` in `CombatContext`; matched enemy
  outranks ordinary picks; far line-breaking enemies are not candidates; short
  side switch also fires on a neighbour who cannot guard.
- Mod: `NmLineGoal` in `CombatAiOverrideComponent.GroupFight.cs`; shaken = an
  unblocked melee hit or an early guard raised to a hold/feint (`Baited`).

## Base from the decode (research/37, 38; `hand_pos`, `update_team_stats`,
## `update_ai` in the 1.011 decomp)
Rank-ordered slots around a smoothed team direction; leash rather than
steering; inverse-square ally/enemy mass building fallback pressure; drift,
hysteresis, lag and desync as the source of micro movement. Warband has no
line matching, no-shove rule or group morale: those are ours.

## Headless numbers (old behaviour -> now)
Old = line layer, line fit and no-shove rule absent, same metrics.

| scenario | shoving | inside a fighting pair | back exposed | in reach |
|---|---|---|---|---|
| 8v8 | 2% -> 0% | 12% -> 0% | 7% -> 6% | 99% -> 96% |
| 8v8 offset | 27% -> 0% | 1% -> 0% | 14% -> 8% | 98% -> 92% |
| 20v20 walled | 44% -> 0% | 14% -> 2% | 17% -> 21% | 96% -> 67% |
| 20v20 scatter | 28% -> 0% | 16% -> 3% | 22% -> 38% | 89% -> 66% |

Open ground 20v20: abreast 97%, exposed 3%, in reach 96%.

## Known weak points
- 20v20 in the walled arena (about 15 m between blocks) does not fit abreast:
  the second rank waits, attacks drop 20-35% versus shoving through, targets
  change more often, and backs are exposed more in the scattered case.
- Two friendly groups on one enemy group each spread over the whole front.
- Slots are recomputed every 0.3 s pass; in-game feel is untested.

## Run
`sim\BattleBoard\run.bat [perSide] [line|offset|scatter|uneven]`
Keys: F slots, L layout, O obstacles. Slot crosses: grey line, red push,
amber giving ground, purple turning to a threat, blue regrouping.
Headless: `--headless <seconds> <perSide> [killEvery] [layout|open]`.

## Follow-up: movement and free look before attacks

In the live `ai148` log, 58% of actor samples in targeting passes were held
by an attack stage. 68% of close-range pair samples (up to 1.65 m) asked for
no movement before the combat FSM even ran. There were two independent
problems: the line zeroed movement during windup, and steering aimed at the
committed opponent throughout the windup and hold. The regular targeting
pass is still about 0.30 s; it now gets time between swings rather than
trying to change an opponent in the middle of one.

Fighters use free look and their safe movement plan during defense,
windup, and up to one feint. A serious step, lost matchup, or threat that
would be left out of view can cancel an unreleased attack. The final turn
into the swing gets at most 0.28 s; if it cannot line up safely, the swing
is cancelled. Recovery leaves roughly 0.85-1.25 s before a new attack.

45-second BattleBoard runs, before and after the FSM change:

| Layout | Releases | In reach | Abreast | Enemy behind | Target flips |
| --- | ---: | ---: | ---: | ---: | ---: |
| 8v8 line | 289 -> 183 | 96% -> 93% | 94% -> 83% | 6% -> 20% | 4 -> 13 |
| 20v20 scatter | 526 -> 310 | 66% -> 79% | 85% -> 76% | 38% -> 25% | 59 -> 51 |

Shoving stayed at 0% across six layouts. The freer movement reduced rear
exposure in scatter but made the straight line less tidy. BattleBoard
cannot verify Bannerlord's animation channels, actual turns, or hit timing.
