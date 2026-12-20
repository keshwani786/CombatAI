# CombatAI Group Fight

## 01 | Fight as a line

**Push together. Pick a fight. Stay close enough to help.**

The goal is a loose infantry line that still looks like a line **after the fighting starts**. Fighters can step in, give ground, or cover a gap without abandoning their neighbors. They don't have fixed spots, and they don't all have to move or swing at the same time.

<!-- diagram: overview -->

### What each fighter is trying to do

- **Pick someone to fight.** When the lines meet, an unassigned fighter looks for a nearby opponent who isn't already covered. Once committed, close in and fight.
- **Stay with the front.** Use nearby teammates to judge where to stand. Move because there's an opening, a gap, or real pressure - not just because time has passed.
- **Look where it matters.** Scan the fight between attacks, aim at the chosen opponent when swinging, and block a genuine threat without having to chase it.

This guide describes what the current design is meant to do. How well it holds up in live 2v2 and 20v20 fights still needs an in-game check.

## 02 | Who fights whom?

**A suggestion is someone worth considering. A commitment is the opponent the fighter intends to close with and attack.** Looking at an enemy or blocking their swing doesn't make them the fighter's new target.

<!-- diagram: coverage -->

### At first contact

If a fighter has no opponent yet, prefer an uncovered enemy nearby that they can actually reach. When two teammates want the same enemy, look for a useful second matchup rather than leaving the other enemy free. Having a commitment should lead to closing and attacking, not standing back to watch the fight.

### Keep a fight that makes sense

A second enemy merely looking at or targeting the fighter isn't a reason to abandon an opponent already in striking range. A real threat or a chance to relieve a teammate can justify a change. Finish an attack that's already underway before switching. If there's no sensible matchup, stay near allies and defend instead of piling in.

**You count as a teammate.** The AI estimates which nearby opponent you're engaging. It doesn't lock your camera or choose a target for you.

## 03 | How the line moves

**Use teammates to decide where to fight. Use the opponent to decide when to step into reach.**

<!-- diagram: line_movement -->

- **On the approach:** Advance roughly shoulder to shoulder. The first fighters to make contact shouldn't make the rest turn back.
- **Once fighting:** Step in when out of reach, then hold if the position is good. Take a short side step to repair a gap, or give ground under pressure if it won't open the line. Avoid crossing through a teammate's fight just to reach an opponent.
- **If separated:** Rejoin at the edge of a nearby friendly group instead of running through its middle. Keep nearby threats in view while repositioning. A close opponent can be worth dealing with before trying to rejoin.

### What the 1.5-2x range idea means

It's room to work with, **not a distance to return to after every swing**. If a fighter is already in reach and alongside teammates, there's no reason to retreat just to step back in again.

## 04 | When to attack or defend

**Attack your chosen opponent. Block whoever is actually about to hit you.**

<!-- diagram: attack_defense -->

### Attack when there's an opening

Choose a target before winding up. Close the distance and make use of a real opening instead of waiting for everyone nearby to lower their weapons. An enemy holding a windup is a reason to pay attention, not an automatic reason to stop attacking.

### Defend without starting a new fight

Fighters pay attention to who's targeting them, but that alone shouldn't raise a guard. If a swing is in view and can reach the fighter, they can turn to block it even if it comes from someone else. A block does not change the fighter's target; afterward, they can resume their original fight.

A fighter who's already releasing their own swing cannot instantly undo it to block. In group fights, a player's kick can prompt a dodge; weapon swings are handled with blocks, not routine dodge hops.

## 05 | Where the AI looks

**Free look between attacks. Direct aim during an attack.** This is the AI fighter's facing, not a change to the player's camera.

<!-- diagram: facing -->

- **Approaching or holding the line:** Face generally along the front and watch nearby threats. While closing on a chosen opponent, keep them in view without staring straight at them the whole time.
- **Winding up and swinging:** Look directly at the committed opponent from the start of the windup through the swing. Return to free look when the attack is over.
- **Blocking from the side:** Turn briefly toward a swing that can actually land. Keep the original target unless there's a separate reason to change it.

**Example:** A fighter closes on the enemy ahead while watching a second enemy on the left. If the second enemy swings into range, the fighter can block left, then turn back to attack the original opponent.

## 06 | What to look for in a fight

The best sign isn't a neat line before contact. It's whether you can still trace a friendly front **while people are swinging**.

<!-- diagram: watch_for -->

- **In 20v20:** Once a few fighters make contact, do the others keep closing, find opponents, and start swinging? Watch for a line that bends locally instead of turning into scattered duels or backing away all at once.
- **In 2v2:** When you and your teammate attack the same enemy, does the free enemy close on you if nobody else is covering you? When you face one enemy each, does your teammate avoid needlessly joining your fight?
- **In a close exchange:** Does the fighter look directly at their chosen opponent during the swing, then look around again afterward? Can they block a believable side attack without changing targets or guarding while nobody swings?
