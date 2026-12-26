# CombatAI Group Fight

## 01 | Fight as one line

**Stay together. Each take one enemy. Help the man beside you.**

The goal is a group that still looks like a group after the fighting starts, not a crowd of separate duels.

<!-- diagram: overview -->

### The five simple rules

- **Line up** next to your friends before you reach the enemy.
- **Take the man in front of you**, not the one you like best.
- **Move together** so everyone keeps someone to fight.
- **Never shove** a friend or walk between two people fighting.
- **Watch your back**, and get help if you are alone.

**Current build:** fighters look farther ahead for approaching threats and choose where to step and look together. When caught between two enemies, they can leave their place in line without dropping their matchup. BattleBoard tests pass; the new response still needs a live Bannerlord check.

## 02 | Lining up before contact

The line is planned while the two sides are still walking toward each other, so nobody arrives with no one to fight.

<!-- diagram: distribution -->

- **Same numbers:** the ends of our line meet the ends of theirs.
- **We have more:** two of ours share one of theirs, spread along the line. A few extra men wrap around the ends.
- **They have more:** we stand a little wider so fewer of them are free.
- **Too many for the space:** the extra men wait just behind.

Nobody has a painted spot on the ground. Each man's place is worked out again about three times a second, so the line can bend and drift with the fight. Fighters keep their left-to-right order, so two friends never try to cross each other.

## 03 | Who fights whom

Your place in the line suggests an enemy. The fighter keeps a workable matchup instead of changing targets every time he looks around.

<!-- diagram: coverage -->

- **An immediate threat can beat the plan.** If your current target is out of reach and another enemy is close enough to strike, the fighter can switch once free to do so. An attack in flight stays with its target.
- **One matchup for feet and aim.** Movement and steering use the same managed assignment. A protective sidestep or glance doesn't discard a reachable opponent. A real hit or lost matchup can still change the choice.
- **Don't chase.** An enemy who is far behind his own line is not worth leaving your place for.
- **Don't walk through a fight.** If the only way to him is between two fighters, pick another.
- **Prefer a safer fight.** When ranking close targets, the map lowers the score of a matchup that would expose your back when you aim at it.
- **You count as a teammate.** The AI guesses who you are fighting and covers the others. It never controls your camera.

## 04 | Moving while in the line

Stand beside your friends, not far in front or far behind. The line gives you an area to fight from, not a spot you must stand on.

<!-- diagram: line_movement -->

- **Know your space.** Each fighter maps nearby allies, enemies and his own pose. Bannerlord checks the ground separately.
- **Mind weapon reach.** Usual spacing is about 86% of melee reach, or 75% in a coordinated push. Below about 68%, look for room to step out.
- **Shift together when possible.** Take a short, clear step and stay within helping distance. If it would expose your back, try a safer step or wait.
- **Feet follow the step, not the camera.** Recalculate forward, back or strafe input from the current movement heading. Ease off near the goal; the engine handles the actual motion.

## 05 | No shoving, no cutting through

Getting somewhere is never worth pushing a friend or breaking up someone else's fight.

<!-- diagram: no_shove -->

- If a friend or a fighting pair blocks the path, **go around only if the alternative leaves a safe position**.
- Bannerlord rejects unclear ground for short escape steps. BattleBoard uses a flat board to test the decisions without terrain.
- If there is no way round, **wait**. A waiting man behind the line is fine. A man pushing through it is not.

The cost: in a tight space fewer men can reach the enemy, so there are fewer swings than when they pushed their way through. That is on purpose.

## 06 | Alone, or caught from behind

<!-- diagram: rescue -->

### Cut off from the others

A fighter who is alone, not yet in danger, and about to face more enemies than friends walks to a friend instead. Any friend will do, not only his old group. He likes one who is already fighting, and a route that doesn't take him past enemies.

### Someone behind you

- **See the approach sooner.** Scan up to 6 m. Judge whether the enemy is closing on you and how soon they could reach you. A player sprinting in from the side matters sooner than a player standing at the same distance.
- **Leave the line if pinned.** Skip the formation step and look for a clear lateral or diagonal exit. Prefer nearby support, but don't let the line pull you back into the pinch.
- **Move and turn as a pair.** A step to one side can place both enemies ahead of you. Choose a heading that covers them rather than spinning toward the newcomer and exposing your back to your opponent.
- **If blocked, defend from where you are.** Use a view that covers both if there is one. If neither a shared view nor an exit is possible, an actual incoming strike can force the fighter to guard one enemy at the expense of the other.

## 07 | Giving ground, and pushing

<!-- diagram: give_ground -->

- **A fooled fighter backs off.** If he raised his guard too early for a held attack or a fake, or got hit, he may step back for about a second.
- **So do the men beside him,** just a little, so there is no hole.
- **Pressure also builds** when more enemies than friends are close. This comes from how the old Mount and Blade games work.
- **Never forever.** Each man can only give so much ground before he has to hold.
- **Push on an opening.** Follow when the step brings the enemy into useful reach without exposing your back. If their line breaks, ours can close in and share opponents rather than hold an empty line.

## 08 | Attack, block, and quick switch

**Attack the man you chose. Block whoever is really about to hit you.**

<!-- diagram: attack_defense -->

- Blocking a swing from the side doesn't change who you are fighting.
- A long held attack can fool a fighter into blocking too early.
- **Quick switch:** if your man is hiding behind his block, or the enemy next to you is busy with your friend and can't guard against you, take one fast swing at him and come back.
- **Move and look first.** Get into place, check who is near you, and only then start a swing. If a threat gets behind you or the target slips out of reach, drop the windup rather than swinging blind.
- **Fewer swings.** There is a short pause after each attack to move, check threats and reconsider the target. Fighters can fake once in a swing. One-on-one duels keep their own rules.

## 09 | Where will I look when I get there?

The camera can turn freely, but the fight gives it a job. Track one close opponent directly. With two threats, keep a usable view when you can, and change the heading as the step opens a better angle. Releasing your own swing still means aiming at your target.

<!-- diagram: facing -->

### Ask before taking the step

- **Before, halfway and at arrival:** could the turn expose my back before my feet get there? Check both enemies, including where their current movement could take them over roughly half a second.
- **At the swing:** if I aim at my committed opponent, does another nearby enemy end up behind me?
- **Compare each enemy separately.** Fixing one blind spot doesn't excuse making another worse. If a new guard changes where I need to look, check the step again.

## 10 | What the simulator shows

These 45-second runs compare the previous rear-watch build with the new paired step and facing. Both use a flat board. These are simulator samples, not game results.

<!-- diagram: numbers -->

- **8v8 line:** time in reach stayed at 83%. No rear exposure was recorded in either run.
- **20v20 scatter:** rear exposure fell from 4% to 3%, and time in reach rose from 59% to 61%. Target changes still rose, from 45 to 70.
- **Checks passed:** early flank awareness, stepping off the line, keeping both threats in view, blocked exits, release and guard checks, and 72 suggestion and commitment regressions.

## 11 | Weak spots

Be ready to see these:

- **Current response not yet tested live.** In `ai153`, fighter #191 asked to turn 107 degrees away from his committed opponent without taking a step. The illustrated fix changes that decision, not Bannerlord's turning physics.
- **Tight spaces:** back rows wait, swings drop, and men change targets more often.
- **Messy 20 against 20:** fighters still get caught from behind, and in some layouts the freer movement loosens the line.
- **Two friendly groups** facing one enemy group both try to cover all of it and can bunch up.
- **Two threats on opposite sides:** no safe view or exit may exist. The fighter may have to hold rather than attack.
- **Different speeds:** threats and facing update faster than group assignments. Turning toward you does not automatically mean switching to you.
- **The map is a snapshot.** Other fighters can move before you arrive. The next update can change the plan.
- **The sim is not the game.** Turning and stopping are approximations. The flat board doesn't verify Bannerlord's terrain checks, animation or weapon behavior.
- **Not checked on their own:** pushing a broken line, and the sideways quick switch.

## 12 | New ideas

None of these are built. They are options to pick from.

### Better lines

- **A working second row:** men behind stand in the gaps and step in when the one in front falls or backs off.
- **Fit the line to the space:** in a narrow spot, make a shorter line on purpose with a second row behind it.
- **Share the enemy:** two friendly groups each take half of the enemy line.
- **Weapons have places:** shields on the ends, long spears just behind.

### Better teamwork

- **Two on one, timed:** when two men share an enemy, one swings while the other waits for the guard to move.
- **Cover me:** a man who is backing off calls his neighbour to take his attacker.
- **Step together:** the whole line takes one pace forward on the same beat.

### Nerve

- A group that is losing friends gets careful and bunches up; a group that is winning gets bolder and pushes harder.

## 13 | Future plan

<!-- diagram: roadmap -->

- **Start small:** compare one opponent, a side threat, and a front-and-rear pinch in BattleBoard.
- **Try the same cases in Bannerlord,** then 6 against 6 and 20 against 20. Check what the fighter actually sees while stepping or guarding.
- **Tune after the live check:** if fighters hesitate too much, inspect which steps were rejected and why.
- **After that,** add the second row and shared enemy lines.
- **Later,** nerve and timed attacks together.

## 14 | Try it yourself

Run `sim\BattleBoard\run.bat 12 uneven` (the number is men per side; the word can be `line`, `offset`, `scatter` or `uneven`).

<!-- diagram: watch_for -->

- **Click a fighter** to see its half-meter map squares. Blue shows its movement heading; magenta shows the planned look under pressure and a gold line with a dot marks the planned exit.
- **Keys:** `F` shows line places, `L` changes layout, `Space` pauses, `.` steps one frame and `P` plays one fighter. Optional walls are not part of the mod-faithful test.
- **Clear logs** turns blue and tells you how many files it deleted.
- **In Bannerlord:** `combatai.spaceinfo <agentIndex>` logs the selected fighter's map. `[GFACE]` adds threat distance, estimated arrival, and the paired movement and facing plan. Compare it with `[RIGMOVE]`.
