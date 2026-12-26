# CombatAI

**Better infantry fights for Mount & Blade II: Bannerlord.** Fighters advance
as a group, keep useful positions in the line, and still fight like individuals.
They hold attacks, feint, block threats from the side, and look for a good moment
to strike instead of piling onto the nearest enemy.

## Attacks, holds, and feints

- **Attacks with timing.** CombatAI's fight logic (FSM) decides when to approach,
  wind up, release, and recover. It reads nearby enemies as well as the current
  opponent: a guard raised toward someone else can leave an opening, while
  multiple attacks aimed at the fighter encourage caution.
- **Held attacks.** A fighter can keep a strike readied to draw an early block.
  They can still move and look around while holding it.
- **Feints and redirects.** Fighters can show one attack direction, then ready
  another without releasing the first swing. Defenders can bite on a feint or
  mistime a block against a hold.
- **Defense before release.** A fighter can drop a readied attack to block.
  Once the swing is released, they finish it rather than steering it onto a
  different enemy.

## Targeting and free look

- **Its own target system.** CombatAI considers which enemies are reachable,
  already covered, or threatening the fighter or an ally. Fighters usually
  stick to a workable matchup rather than switching to whoever is nearest.
- **Free look, no fixed target camera.** Choosing an opponent doesn't force
  a fighter to stare at them. They can strafe while watching a second threat
  or turn to block an incoming strike without changing targets. They aim at
  the opponent when it's time to release the swing.
- **Quick target switches.** If the current opponent covers the attack and a
  nearby enemy leaves a safe opening, a fighter can switch for one quick swing
  and return. Teammates still count the original opponent as covered during
  the switch.

## Movement and fighting as a group

- **A line that moves with the fight.** Fighters advance together, spread across
  the enemy front, and try to fight from their place in the line instead of
  chasing targets through each other. They adjust to gaps and rejoin nearby
  allies when separated.
- **Room to swing.** Fighters use their weapon reach to close without crowding.
  They look for a clear step around allies, obstacles, and other fights; if
  they can't find one, they can hold. A step to give ground has an endpoint
  instead of backing away farther each time the fight is reassessed.
- **Two-on-one awareness.** A fighter can spot a closing flank before the
  second enemy is in reach and leave their place in the line to look for a
  step that keeps both opponents in view. On the attacking side, an
  otherwise idle ally can help the player when already within their own weapon
  range and able to fight without crossing another pair. It isn't a chase order
  or a guaranteed swing.

## Where to try it

The current group fight is for **foot melee**: supported infantry on Charge
orders in field and custom battles, and group practice in the town arena.
With the arena integration, you can also try a duel, a spar, or **Defend
against two**.

This repository is shared for review and design discussion. It does not
include a standalone installable module. See the [license](LICENSE).

Thanks to shortjake, the Arena Overhaul / ArenaOverhaulRedux and MasterStrikes
authors, and the EasyHook, Harmony, and MCM projects.
