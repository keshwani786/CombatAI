# CombatAI Group Combat — Complete Design

## How to read this document

This is the full design of the group combat system: what fighters perceive,
how they choose targets, how the line forms and moves, how individuals move
and look, how they attack and defend, and what is known to work or not work.
It is written at the design level — the reasoning and the rules, with the
tuning values that shape behavior. It is the single reference document; older
design notes are historical background.

**Build reference: December 26, 2026.** This describes the installed managed
infantry group-fight build, including bounded give-ground and one nearby
player-assist matchup. Live observations and proposed next changes are kept
separate from the rules already in the build.

The one-sentence summary: **a group of fighters should behave like a group —
perceive the fight as a group, spread across the enemy as a group, move as a
group, give and take ground as a group — while each fighter still fights his
own opponent with his own feet, eyes, and weapon.**

---

# PART I — WHAT THE SYSTEM IS FOR

## 1. The problem

Unmodified, every fighter in a melee is an independent duelist. He picks an
enemy, chases him wherever he goes, and ignores everything else. The visible
consequences:

- fighters run between pairs who are already fighting, or straight through
  their own teammates, to reach a target;
- everyone chases, so the battle scatters into pairs spread across the field;
- fighters turn their backs to enemies standing right next to them;
- nobody helps anyone; a 2v1 happens by accident, not by intention;
- there is no line, no front, no sense of which way the battle is going.

## 2. The design goals

**Grouping.** Fighters form up before contact and stay grouped during the
fight. Any nearby friendly group may be joined — not just the one a fighter
started in. A lone fighter near a lone friend forms a group of two. A lone
fighter inside a disordered crowd may peel off with one other lone fighter
into a safer small group. Small groups can merge when it does not expose
anyone.

**The line.** Once the group meets the enemy, fighters stand shoulder to
shoulder — roughly two to three steps apart — facing the enemy front. The
line is not rigid: each fighter has a desired place on a moving line, not a
fixed spot on the ground. The line bends, drifts, compresses and stretches. What matters is
that fighters stay abreast of each other, at a similar depth, covering the
enemy front rather than clustering on one part of it.

**Fighting in formation.** Fighters fight from the line, not instead of it.
If a target cannot be reached from where the fighter stands, the first answer
is to shift along the line — and the neighbors shift with him so the line
moves as a piece. Small deviations are fine; the fighter should prefer to
pull his opponent into a position where the fight can happen without breaking
the line. A fighter never abandons a formed line just to chase someone
isolated. When two fighters share one opponent, that pressure should happen
from within the formation, not by one of them running off.

**Coverage.** Targets are distributed across the enemy line so the enemy is
covered end to end. When both lines are the same size, flank meets flank —
each fighter gets the opponent across from him. When sizes differ, the line
spreads or doubles up deliberately rather than randomly. Nobody fights a
losing duel alone while a free enemy stands next to him, and nobody piles
onto a fight that is already covered while a free enemy is available.

**Awareness.** A fighter always knows what is around him: where friends are,
where enemies are, who is coming at him and how soon they will arrive. He
never exposes his back to an enemy within roughly one and a half to two
weapon lengths if he can avoid it. Threats stay in view while he fights.
Facing, movement, and target choice all come from this spatial picture —
never from abstract rules disconnected from positions.

**Reactions.** A fighter caught between two enemies — one in front, one
behind — stops worrying about his place in the line and worries about his
position and his eyes. He steps out of the pinch, preferably toward friends,
and arranges himself so both enemies stay in front of him. He does not spin
to face the new attacker and hand his back to the old one. Defense against a
side attack means turning enough to block or watch — it does not mean
abandoning his opponent.

**Battle rhythm.** A baited hold or a hit through guard adds to pressure.
When a fighter yields, the fighters beside him may give a little with him.
The line can bend backward, but yielding has a budget and a single step
does not keep extending behind the fighter.
When the enemy formation dissolves, the balance flips: fighters push,
outnumber, and finish rather than politely holding a line against a broken
enemy.

---

# PART II — HOW A FIGHTER SEES THE BATTLE

Everything starts from perception. There are three levels: what the group
knows together, what the formation looks like, and what each fighter knows
about his own immediate surroundings.

## 3. The shared picture of the battle

Several times a second, the system takes a snapshot of the whole fight: every
combatant's position, velocity, side, current action, weapon reach, and who
they are committed to fight. All group-level decisions in that interval are
made from this one consistent snapshot — never from a mixture of different
moments. Between group snapshots, fighters still update local decisions
using live positions and action states. A new threat can change a guard,
heading, or step without waiting for a new target assignment.

**The player is part of the picture.** A human player does not publish an
intention, so the system infers one. Enemies within about six meters of the
player are scored by how closely the player's view aligns with them, with
closer enemies favored and a bonus for one who recently struck the player.
The strongest consistent alignment is treated as the player's focus. Changing
the inferred focus requires the new alignment to hold for a fraction of a
second and to clearly beat the old one — a quick glance does not count, but a
sustained look does. A brief look away is forgiven for about a second.

This one inference feeds both sides: the enemy being looked at knows someone
is coming for him, and the player's teammates treat that enemy as already
covered, so they do not pile onto the player's fight. It is deliberately easy
to defeat — the player simply looks elsewhere — because it is an estimate,
not a lock.

## 4. Groups and formations

**Groups** are proximity clusters: fighters of the same side within a few
steps of each other can chain together into a group. The link is about
four meters between neighbors, not four meters from a group center.
Groups are soft — they form,
merge, and dissolve as the battle moves. They are not permanent squads with
commanders; they are simply "the fighters close enough to act together right
now."

**Formations** are stricter. Within a group, a formation fragment is a chain
of fighters who face roughly the same direction, stand within chaining
distance, and are at roughly the same depth along their shared facing. The
facing used here is each fighter's real look direction — a formation is
something fighters *do*, not something they are told. A sideways gap wider
than about 2.3 meters breaks the line at that point, splitting the fragment
in two.

A group whose members are mostly in one formation fragment is a formed group;
a group fragmented into pieces is not. This distinction matters because the
organized clash — two lines meeting — only exists between formed groups.
Everything else is local skirmishing and is handled locally.

**The line of contact** is where two formed groups actually meet. It is found
by looking at every engaged pair across the two groups — enemies close to
each other and facing each other — and fitting a line through the midpoints
of those pairs, trimming outliers so one stray pair cannot distort it. The
straight segment is refitted as the fight moves. It is a description of what
is happening, not a command.

## 5. What each fighter knows: the personal map

Every fighter maintains his own small map of the world around him, centered
on himself but fixed in the world:

- **His own state**: where he stands, which way he is looking, and which way
  his body is aligned for movement — these are separate facts and can differ
  during a turn.

- **The people around him**: every fighter within about six meters, friendly
  or hostile, with their positions. The nearest ones — within a few steps —
  are also physical obstacles that block movement.
- **The ground** (in the game itself): how far he can move before something
  stops him. The directional view is refreshed over time, and a chosen
  direction is checked for actual travel before the step is applied.

The crucial rule: turning his head does not rotate the map. The world stays
where it is; only his view moves. This sounds obvious, but it is the
foundation of everything else — a fighter can only reason about stepping
sideways while looking forward if "sideways" is a place in the world and not
a direction relative to wherever he happens to be looking.

From this map, the fighter can answer the questions that drive every later
decision:

- *If I step there, do I sweep through someone's body?* Steps go around
  people or wait — nobody shoves through.
- *If I step there, who ends up behind me?* Checked at the start of the step,
  halfway through, and on arrival — under the direction he is looking now,
  the direction he will need to look to fight, and the exact direction he
  must aim to strike his opponent. A step that fixes one blind spot but
  creates another is not a safe step.
- *If I swing at my opponent from there, is my back open?* The exposure from
  turning to aim is measured before the position is ever used.
- *Where are my friends?* Positions closer to friends are better — support
  is safety.

## 6. Threat awareness — seeing the danger before it arrives

Beyond static positions, each fighter tracks which enemies are a *threat in
motion*. For every enemy in awareness range, he estimates: is this enemy
coming for me, and how soon could he reach me?

An enemy counts as approaching when he is moving mostly toward the fighter,
closing fast enough to reach his own striking distance within about a
second, and at least loosely oriented toward the fighter. The orientation bar is deliberately low for a
human player — a player sprinting toward someone's back is dangerous even if
he is not perfectly aimed, because players feint directions constantly.

Threats are scored by proximity, by whether they are outside the fighter's
current view (the unseen ones matter most), and by whether they are mid-swing
or merely walking past. A passive distant enemy is ignored entirely — the
system must not flinch at bystanders. The highest-scoring threat becomes the
fighter's **pressure** for that moment: the enemy he must keep in view and
plan around.

Two things are critical about pressure. First, it arrives *early* — while
there is still time to step, not when the attacker is already in reach.
Second, **pressure is not a target**. Noticing someone can change how the
fighter looks, steps, or blocks without changing whom he fights. The same
enemy may qualify for a real switch through the separate commitment rules,
for instance as an immediate attacker with no viable answer.

---

# PART III — WHO FIGHTS WHOM: THE TARGET SYSTEM

## 7. Suggestions and commitments

The target system is built on a deliberate separation between **suggestions**
and **commitments**.

A suggestion is information: "these enemies near you are relevant, and here
is how suitable each one is." Every fighter carries a set of relevant
suggestions built from the shared
picture: who is in front, who is to the sides, who is free, who is already
fighting whom, who is coming at the fighter, what it would cost to reach
each one. A suggestion is never an order.

A commitment is the fighter's own decision: "I am fighting this one."
Commitments are sticky — once made, they persist through noise — and they
are visible to everyone, because other fighters' decisions depend on knowing
who is already committed to whom.

This separation is what stops the two classic failure modes: target flicker
(reacting to every passing stimulus) and target rigidity (never reacting to
anything). Suggestions flow constantly; commitments change only when the
rules say the situation genuinely changed.

## 8. The commitment rules, in priority order

When a fighter is free to choose, his options are ranked by tiers. Higher
tiers always beat lower tiers — a better-graded candidate in a lower tier
can never jump above a higher one.

**Tier 7 — answer a real attacker.** An enemy who is committed to attacking
the fighter, or who recently hit him, and who is close enough to strike,
must be answered. Nothing outranks self-preservation. Even this has limits:
an attack already in flight finishes first — you do not abandon a swing
halfway through.

**Tier 6 — immediate threats.** Other validated incoming threats that need
answering now.

**Tier 5 — local relief.** A fighter not currently tied up can pick up an
unclaimed enemy who is attacking a nearby friend — rescuing a friend from a
2v1 — without waiting for the sustained-pressure timer. This is deliberately
local: relief across the whole battlefield would scatter the line.

**Tier 4 — approaching enemies.** A fighter who is not yet engaged prefers
an enemy who is already coming toward him over one standing further away,
other things being equal. This is how the lines meet cleanly instead of
everyone crossing past each other. Within the line, a matchup that fits the
fighter's place in the line is promoted to this tier even if it would
otherwise be ordinary — the line's shape is a targeting input, not just a
movement input.

**Tier 3 — sustained help.** If a friend has been under attack by two or
more enemies for several seconds and the fighter is close enough to help,
helping outranks ordinary coverage. The timer matters: brief 2v1s are normal
in a melee; only sustained pressure needs deliberate rescue.

**Tier 2 — the incumbent or a free enemy.** Keeping the current opponent is
worth as much as taking a free one — stability is valuable in itself. The
exception: if the current opponent is already shared by two or more
fighters, the incumbent drops a tier, because a free enemy is then clearly
more useful than piling on.

**Tier 1-0 — graded fallback.** When nothing else applies, the best-graded
suggestion wins, and a weak matchup is still better than standing idle.

## 9. What shapes the grade

Within a tier, candidates are compared by grade. The grade folds together:

- **Distance and approach cost** — closer is better, but what matters is the
  real cost of getting there, not the straight line.
- **Front arc** — enemies in front are better than enemies to the side.
- **Crossing** — a candidate whose approach crosses other fighters is worse.
- **Fit with the line** — a matchup that can be fought from the fighter's
  place in the line is strongly favored; one that would break the line is
  heavily penalized and mostly excluded.
- **Exposure** — a matchup that would expose the fighter's back when he aims
  at it is graded down. The map answers this, not a guess.
- **Lone enemies** — an isolated enemy nearby is a slightly attractive
  target; an isolated enemy *far away* is a trap. Walking across the whole
  melee to chase a straggler abandons the battle, so distant loners are
  graded down hard. This directly encodes the user's rule: never leave the
  formed line to chase.

## 10. Stability: hysteresis and retention

Commitments would flicker uselessly if they changed the instant a marginally
better option appeared. Several mechanisms prevent that:

- **An action can reserve a matchup.** A swing already released is not
  redirected. A held attack or active guard can defer a switch; a ready
  attack can still be cancelled into defense or dropped for an eligible
  quick opening. Keeping the target is not the same as forcing the swing.
- **Melee stickiness.** Once actually engaged with an opponent at close
  range, the fighter keeps him unless a higher-tier rule fires. Marginal
  alternatives do not pull a fighter out of a fight he is in.
- **Switch confirmation.** Ordinary upgrades require the better option to
  persist for most of a second before the switch happens. Noise cancels
  itself out.
- **New-matchup grace.** A freshly met opponent gets a moment to become a
  real fight before anyone considers trading him away.
- **Exposure override.** The exception to stickiness: if the fighter is
  being attacked from behind or the side by someone close, staying is worse
  than switching, and the sticky rules yield.

## 11. Arbitration: resolving conflicts between teammates

Each fighter commits individually, but the team must not end up with five
men on one enemy and four enemies free. So after everyone has stated a
preference, a centralized pass resolves conflicts:

- The strongest claim on each enemy wins. The loser takes his next
  suggestion.
- All existing commitments are reserved first — an active commitment cannot
  be stolen out from under a teammate by someone planning ahead.
- Sharing is capped: at most two fighters per enemy under normal
  circumstances. If every legitimate suggestion is claimed, a fighter may
  join a one-on-one fight to make it two-on-one — but never pile onto a
  fight that already has two through ordinary sharing. Existing claims and
  urgent self-defense are handled separately; this is not a promise that
  three attack animations can never overlap in a live fight.
- If even that is impossible, the fighter takes an explicit **hold**: he
  stays available, supports, defends, and waits for the picture to change.
  A fighter in hold never starts opportunistic attacks — he is a reserve,
  not a loose cannon.

**Helping the player without breaking the line.** When an enemy is covered
only by the player and is within the player's melee release range, one
otherwise unmatched teammate can join if that enemy is already within the
teammate's own release range and in front of them. The same range allowance
applies to both: up to about 105% of personal melee reach. The teammate's
lane and formation fit must permit the fight. This is a fallback after
ordinary matchups, not an order to chase or a license to add a third
attacker. It gives the teammate an opponent; the usual rules still decide
whether to ready a swing, hold it, defend, or release.

## 12. The temporary quick switch

A fighter may take one fast swing at a neighbour of his opponent and come
back. The trigger is an **opening**: an enemy beside the target whose guard is
raised somewhere else, who is swinging at somebody else, or who is simply
looking away; or the target himself holding a block that cannot be got round.

- The fighter reads every enemy within reach, not only his own: who is
  blocking, who is loading, who is swinging, and at whom.
- If his opponent covers the loaded attack and a neighbour is open, he can
  drop the ready and wait for the switch to be granted. The opening still
  has to pass the normal reach, safety, and matchup checks.
- The window allows one quick swing and can end sooner if it becomes
  unsafe or the candidate is lost. Return to the primary if that matchup is
  still valid; otherwise choose normally. A cooldown separates switches.
- **Teammates are told it is a switch.** The original opponent stays claimed
  for the whole excursion, so nobody abandons their own matchup to pick up a
  man who only looks free.

## 13. What targeting deliberately does not do

- It does not react to being *looked at* — only to being committed-at,
  closed on, or hit. Noise in the enemy's facing is not a threat.
- It does not chase: no matchup is valid if pursuing it means abandoning
  the fight. The pursuit-cost rules and the line-fit rules both enforce
  this from different directions.
- It does not change because of defensive needs. Blocking an attacker,
  watching a threat, stepping out of a pinch — none of these are target
  changes. If the original opponent is still valid, the fighter is still
  committed to him when the defensive moment passes.


---

# PART IV — THE FIGHTING LINE

## 14. What the line is

The line is the group's answer to a formed enemy: a shared, shifting
arrangement of fighters abreast of each other, facing the enemy front. It is
deliberately **not** a formation in the strategy-game sense. Fighters do
have desired places with forward depth and lateral spacing; those places
move with the line instead of being fixed spots on the ground. The line
remembers left-to-right order, eases depth against nearby neighbors, and
avoids sending a fighter through another exchange just to reach a slot.

The line exists to solve four problems at once: covering the enemy front end
to end, keeping friends close enough to support each other, preventing
crossing and crowding, and giving every fighter a place he can fight from.

## 15. How the line forms

When a group approaches the enemy, the line assembles in stages:

- **Assembly**: fighters close up toward a rough grouping — not yet a line,
  just proximity. Laggards hurry; nobody fights yet.
- **The advance**: the group moves toward the enemy together. Individual
  matchmaking may already be happening in the targeting layer, but movement
  is still collective.
- **Contact**: the line starts planning in the approach, at about 12 meters,
  and stays active across a larger gap, roughly 14 meters, rather than
  flickering on and off. Fighters spread along the enemy front instead of
  stacking behind each other; as they engage, the current matchup can
  adjust the place without freely swapping neighbors.
- **Fighting**: the line becomes a reference, not a commander. Fighters hold
  roughly their lateral positions, drift with their neighbors, and deviate
  only as far as their matchup genuinely requires.

If the group takes casualties or fighters separate, the line repairs itself:
fighters shift sideways to close gaps, and if the whole line has drifted,
it recenters. Repair is continuous and gentle — small corrections, never a
visible reshuffle.

## 16. Depth and spacing

The depth of the line — how far forward or back each fighter stands — is not
dictated. Instead each fighter manages his own depth within a shared frame:

- The natural fighting depth is at weapon reach from the opponent — close
  enough to strike, not so close as to crowd.
- Fighters prefer to be roughly abreast of their line neighbors. A fighter
  noticeably ahead of the line feels exposed; a fighter noticeably behind is
  not fighting. Both drift back toward the line, within limits.
- When the matchup demands deviation — chasing a retreating opponent, giving
  ground under pressure — the deviation is bounded. Beyond the bound, the
  fighter treats the matchup as unfightable from the line and the targeting
  system is allowed to reconsider. This is the mechanism that makes "fight
  in formation" enforceable: the line defines which fights are possible.

Lateral spacing aims for about 1.05 to 1.6 meters between neighbors — close
enough to support, wide enough to swing. Depth follows the opposing front
and weapon reach. A normal line station is set at about 86% of reference
reach from the enemy front; local fighting distance is a separate decision
adapted to the fighter's own matchup.

## 17. Modes of the line

The line as a whole has modes that change what individuals do:

**Hold** — the normal state. Fight from the line, keep spacing and depth,
let matchups play out.

**Push** — the group has a clear local advantage: it outnumbers the enemy
front, or the enemy line is broken. Fighters close past normal reach depth,
press their opponents, and accept more crowding to finish fights. Push is
not a charge — it is the whole line leaning forward together.

**Give ground** — a localized reaction, not a mode of the whole line.
Nearby pressure builds the case for yielding, and a bait or a hit through
guard can add to it. The planned step yields about 0.7 meters of depth from
where it began. Rechecking the fight does not move that endpoint farther
back. Immediate neighbors can ease back a little, so the line bends rather
than opening a hole. Each fighter still has a limited give-ground budget;
this change does not adjust normal fighting distance or formation places.
An emergency step to keep two opponents in view is a separate decision.

**Rejoin** — a fighter separated from the group — by knockback, pursuit, or
bad luck — abandons whatever he is doing and returns. Rejoining outranks
nearly everything except answering an immediate attacker. A fighter who is
back with the group is worth two alone; this is also why targeting grades
down far chases, so separations rarely happen in the first place.

## 18. Relief and reserves within the line

Because the line is shared, one fighter's trouble is visible to the rest:

- A fighter under 2v1 pressure draws help from a free or winning neighbour,
  who shifts along the line rather than charging across the field.
- When the line has more men than the enemy front has room for, the surplus
  waits a step behind and wraps round or fills in as places open.
- A fighter with no valid matchup holds, watches and defends instead of
  piling onto a fight that already has two.

Swapping out a wounded or losing fighter is not part of the design today: the
line does not look at health.

## 19. The line versus the pinch

The most important rule in the entire design concerns priority. **When a
fighter is caught between enemies — attacked from front and rear at once —
his place in the line stops mattering.** In priority order, he must:

1. not be dead — answer real attackers, block what must be blocked;
2. not be surrounded — move to a position where his enemies are in front of
   him, even if that position is far from his line slot;
3. then worry about the line.

A fighter who holds formation while two enemies flank him is obeying the
letter of the design and violating its purpose. The line exists to keep
fighters safe; when the line itself is the trap, movement and facing win.
This priority is explicit in the movement design in Part V.

---

# PART V — MOVEMENT AND FACING

## 20. The principle: movement and facing are one decision

The hardest-won lesson of the project, confirmed repeatedly in live testing,
is that stepping and looking cannot be planned separately. The reason is
physical: where a fighter *can* step depends on where he will be looking
(because he must defend while moving), and where he *should* look depends on
where he will end up standing (because the arrival position determines what
is in front of him).

**The same matchup drives movement, steering, and attacks.** The group
gives each fighter a desired place and a committed opponent. The movement
decision asks where the fighter can stand; steering asks where to look
from that position. A second threat can change both answers without
silently replacing the matchup. If there is no commitment, the fighter
can still follow the group, recover position, or defend, but cannot start
a new offensive swing just because an enemy is nearby.

## 21. Where a fighter wants to stand

In an ordinary fight the ideal position is:

- about nine tenths of weapon reach from the opponent: far enough not to
  crowd him, close enough that the swing lands without a chase. A coordinated
  push closes to about four fifths;
- never body to body with any enemy, the target included;
- roughly abreast of line neighbours;
- with no second enemy behind or beside him outside his view;
- close to friends rather than isolated.

When no emergency step is needed, the fighter moves toward his place or
holds if he is close enough. Short exchange steps can press an opening,
make room against a ready threat, take a safe outside angle, or repair
drift. These are distinct from the line's budgeted give-ground: they depend
on the immediate exchange and may be vetoed by the local map.

## 22. Pressure repositioning: the 2v1 escape

When a second enemy becomes a real threat — approaching fast or already
close — the standing-position logic is replaced by pressure repositioning.
The fighter evaluates a fan of candidate steps around himself: short steps
in eight directions, with candidate lengths of about 0.3, 0.7, and 1.25
meters. Holding position is also a candidate. The fighter judges a
*position plus a facing* over about half a second of predicted motion:

**The step must be physically possible** — clear ground, no bodies in the
corridor. Steps that would sweep through anyone are discarded outright.

**The arrival position must not create a blind spot.** For every nearby
enemy, the design asks: if I stand there and look the way I plan to look,
where is this enemy relative to my facing? An enemy deep in the rear arc —
especially a close one — is heavy cost. An enemy in the front half is fine.
The check runs at three moments: the start of the step, the midpoint, and
the arrival. A step that ends safe but walks the fighter's back past someone
halfway through is still rejected.

**The facing must keep both enemies in view if possible.** The ideal facing
is one where the committed opponent and the pressure threat both sit inside
the fighter's forward vision — the fighter watches the pair of them, ready
to guard whichever attacks. When geometry makes that impossible, the facing
compromises toward the more dangerous enemy while the step works to make
the geometry better. It avoids a blind turn toward the newcomer when
possible. An imminent strike can demand a stronger turn to guard; that is
a defensive interruption, not a safer new place or a new commitment.

**Positions near friends score better.** The natural resolution of a pinch
is to slide toward support: a step that moves the fighter toward the nearest
friendly fighter both escapes the pinch and creates a 2v2. A step away from
everyone, even if geometrically safe, scores lower.

**Steps that improve the pinch are preferred over standing still — but a
step that worsens exposure is worse than not stepping at all.** If no
candidate step is safe, the fighter holds position and defends. Standing
still in a bad position is sometimes correct; stepping into a worse one
never is.

This is distinct from the line's bounded give-ground step. Several short
pressure steps can still add up to a long retreat if the fighter keeps
finding a better view farther back. The latest arena session shows this
failure: the fighter held both opponents in view but kept conceding ground.
The open design question is when enough room has been made to hold, or
whether a lateral step can preserve both coverage and striking distance.

## 23. How facing behaves moment to moment

**Steering is not movement.** A requested look direction can differ from
the fighter's actual view and from the heading that turns a step into
forward, backward, or sideways movement. The fighter may look diagonally
toward a threat while continuing a lateral step. The intended heading
normally follows these priorities:

1. **When aligning for release or releasing**, the fighter aims at the
   opponent selected for that swing rather than keeping the free-look
   heading. Ready attacks and feints have not committed to this yet.
2. **When guarding or defending**, the fighter looks at the attacker — and
   here the one deliberate facing exception exists: the guard direction is
   *blended* with the joint threat-coverage direction. The fighter turns
   enough to defend, but no more than needed, keeping as much of the rest
   of the threat picture in view as the defense allows.
3. **When nearby and uncontested**, the fighter tracks the live bearing of
   the committed opponent. At distance or without a clear matchup, the
   group front guides the advance and look.
4. **Under pressure with no guard need**, the joint step-and-look decision
   can hold a heading that covers both threats rather than recentering on
   either one every time they move.

A normal rear approach does not necessarily spin the fighter around. The
design distinguishes between *knowing* and *reacting*: a distant or
slow-approaching rear threat changes positioning and awareness; an imminent
rear strike draws the eyes. In between, the fighter repositions so that the
question resolves itself.

## 24. How steps are executed

Once a step is chosen, execution is physics, not planning: the game engine
moves the character, and exact distances can never be predicted precisely.
The design accepts this and plans in consequence:

- Steps are short — roughly a half-second of movement, about a meter — and
  are re-evaluated continuously. There are no long pre-committed paths
  during combat.
- The world-space direction of the step is converted into the movement
  inputs appropriate to the fighter's *current* facing — forward, back,
  strafe, or a diagonal blend — and that conversion is updated as the body
  actually turns. A curved path is normal and expected: the fighter turns
  while stepping.
- Measured movement characteristics are inputs, not assumptions: the
  calibration experiments showed roughly a meter per half-second step from
  rest, with some carry-through after input stops, and turns that are not
  constant-rate. Planning tolerances are sized accordingly — the design
  never depends on centimeter precision.
- A step can stop when the route or threat picture changes. A new guard
  can also veto a step if turning to block would leave a blind spot.
  Deliberate locomotion is suppressed during release alignment and the
  released strike; this does not mean the animation itself cannot move
  the fighter.

## 25. What movement never does

- It never pushes through bodies. If the corridor is blocked, the step is
  not taken — even when the target logic would love it.
- It never crosses between an engaged pair. The space of someone else's
  fight is occupied, socially as well as physically.
- It never accepts a position whose exposure was not evaluated. "Reachable"
  is not "acceptable" — this distinction, introduced after live testing
  showed fighters stepping into exposed positions, is now load-bearing
  throughout the design.
- It never serves the formation at the expense of survival. Formation is a
  means; coverage and positioning are the end.


---

# PART VI — FIGHTING: ATTACK, DEFENSE, AND THE MOMENT OF STRIKING

## 26. The shape of a fight

The combat state machine (FSM) runs the exchange within the chosen matchup.
The stages have different jobs:

1. **Approach or wait.** Move to a usable position or hold it, read the
   opponent and nearby actions, then decide whether the moment is worth a
   quick, normal, held, or feinted attack.
2. **Wind up and hold.** Ready a direction while keeping the ability to
   step, turn, and drop the attack to defend. A blocked line can invite a
   redirect instead of an immediate release.
3. **Feint and re-ready.** Cancel the old ready with a brief guard and
   ready the new direction without committing the original strike. The
   repositioning and defense rules still apply during the redirect.
4. **Align and release.** Check range and exposure, align to the swing's
   target, and release only when sufficiently centered. Before the swing
   actually leaves the ready, an unsafe opening can still cancel it.
5. **Recover.** Finish the swing, take a short recovery beat, and return to
   approach. A short, context-sensitive reset helps decide when the next
   attack can start; it does not discard the target.

In group combat, everything in this part operates under one additional
constraint that did not exist in duels: **every attack decision is made
against the background of the threat picture.** A swing that would be
correct in a duel can be suicide in a melee.

## 27. When the fighter attacks

The governing rule: **before the actual release, defense can interrupt
the attack.** The difference between entering release alignment and the
weapon actually swinging matters.

- **To load:** the opponent must be the committed one, within about 135%
  of personal reach and roughly in front. An incoming release, the reset
  after an exchange, or a required return to the line can delay the start;
  ordinary stepping alone does not forbid it.
- **While loaded:** feet and view are still free within the safety limits.
  The fighter can wait as far out as about 160% of reach, not swing from
  there. A lost matchup, an incoming threat, an eligible quick-switch
  opening, or a ready lasting about 2.2 seconds can end the hold.
- **To release:** the opponent must be within about 105% of reach, nearby
  pressure must stay in view when turning to aim, and the turn must not
  expose the fighter's back. If a safe release is not yet available, the
  fighter can stay loaded briefly. Final alignment has up to about half a
  second; failure to align safely cancels rather than forcing a strike.

**What the neighbours are doing sets the temper.** An opening nearby means
press: the pause before the next attack shrinks. Two or more swings loaded at
the fighter means patience: the pause grows. Being outnumbered is not by
itself a reason to stop attacking.

## 28. Holds, feints and falling for them

Held attacks and feints are a normal part of group fighting, not an exception.
The ordinary attack choice gives held attacks about a 35% share and feints
about 30%, before quick openings and reactive redirects. A feint chain is
bounded at four redirects. They are performed with the camera free, so the
fighter keeps watching the fight around him while he baits.

Fighters also **fall for them**. Facing a long hold, a fighter will often
flinch into a block; facing a feint, his guard often goes to the faked line
and stays there for a moment. That moment is deliberate: it is the opening
the man loading, or his neighbour, can see and strike.

## 29. Defense: blocking without abandoning the fight

Defense in group combat is built on one principle: **guarding is not
retargeting**. When a side attacker strikes, the fighter blocks the strike —
turning enough to defend, as described in facing — but his commitment, his
positioning intent, and his plan remain anchored on his own opponent. The
block is a moment; the fight continues.

The defense layer itself is the duel-proven system: anticipation from the
attacker's windup, direction estimation, timed blocks rather than held
panic-guarding. In group combat it additionally listens to the threat
awareness layer, so a fighter who knows a second enemy is closing can
pre-position his guard rather than reacting at the last frame.

After a successful defense, the fighter does not freeze or fixate. He
returns to his plan: the step he was making, the opponent he was fighting,
the position he wanted. Defense is an interruption, not a change of mind.

## 30. Hit reactions and giving ground

When a fighter is hit — or baited into a bad block — the reaction is
physical before it is tactical. A bad exchange adds to local pressure; it
does not order an automatic retreat every time. When the line calls for a
step back, the fighter yields a bounded amount and can stop early if the
step becomes unsafe. Neighboring fighters may ease with him. When the
give-ground budget is spent, the line no longer asks for another retreat
on that basis. A real flank or incoming strike can still justify a
separate defensive step.

## 31. Deaths, gaps, and the changing fight

The melee constantly invalidates the picture: opponents die, friends die,
new enemies arrive. The design handles this through cadence rather than
reaction: perception refreshes continuously, commitments re-evaluate on
their steady rhythm, and the arbitrated redistribution absorbs losses in
the next planning cycle. A fighter whose opponent dies does not lunge at
the nearest body — he becomes available, and the same rules that built the
original distribution build the next one. The visible result should be the
line closing up and flowing toward the remaining fighting, rather than
individuals scattering.

---

# PART VII — THE BATTLE AS A WHOLE

## 32. Outnumbering and finishing

When the local enemy front is weak or broken and the group has enough of
an advantage, the line can switch from holding to a push. The tactical goal
shifts from coverage toward concentration:

- Free fighters can join a suitable nearby fight within the normal sharing
  rules rather than pursue an isolated enemy farther away.
- The push allows a wider adjustment around the line place and aims a little
  closer to the opponent. It still checks body space, crossing and exposure.
- Chasing restraint remains in force even here. The battle is finished by
  concentration, not by every fighter sprinting after a different runner.

This is a local change of mode based on nearby numbers and how well formed
the two sides are, not a separate army-wide finishing order.

## 33. Losing gracefully

When *our* side breaks up, a separated fighter can rally toward friends
unless a close threat requires an answer first. As positions change, the
group picture can reconnect fragments and find a new local front. Under
two-threat pressure, a route toward friends is favored if it improves
coverage. The aim is mutual support rather than isolated last stands;
there is no separate army-wide morale, wound rotation, or retreat policy
described by this infantry group-fight design.

## 34. What the player should feel

Success in this design is measured in how the battle reads to a human
inside it:

- The enemy comes at you as a line, not a mob. You can see the front.
- When you engage one fighter, his neighbors notice you. You cannot freely
  farm isolated duelists.
- When you circle behind someone, he does not pirouette and hand his friend
  his back — he slides, turns partly, keeps you both in view, and his
  friends start caring about you.
- When you bait, they give ground — a little. Then they stop giving.
- When their line breaks, they stop being polite.
- Nobody ever runs through you or through each other. Nobody ignores a
  sword at their back. Nobody chases you across the map while the battle
  is decided behind them.

---

# PART VIII — VERIFICATION AND KNOWN STATE

## 35. How the design is tested

The design is verified at three levels:

**The simulator.** A whiteboard-scale reimplementation of the same decision
logic — same rules, same tuning values — runs battles at high speed and
measures them: how much time fighters spend abreast of their line, how
often backs are exposed to close enemies, how much time is spent in reach
of an opponent, how often commitments flip. The simulator is a design
instrument, not a physics replica: it answers "do the rules produce the
intended shapes" cheaply and repeatedly, before any live test.

**Regression scenarios.** Scripted situations — a rear approach on an
engaged fighter, a 2v1 pinch, a line meeting a line, a baited fighter —
check specific behaviors. Two additional checks cover an idle teammate
releasing a swing alongside the player and a retreat keeping its original
endpoint after the fighter has already moved.

**Live play.** The final arbiter. The simulator cannot measure how the
fight *feels*, and several important failures (the blind rear turn, the
stale-bearing stare, the movement freeze) were found only in live play and
only then reproduced in the simulator.

## 36. Current measured state

**Controlled simulation.** Compared with the preceding good build in
matched 45-second fights:

- **8 against 8 line:** retreats longer than one meter fell from 36 to 0;
  time in reach rose from 81% to 91%, and fighters abreast rose from 93% to 100%.
- **20 against 20 scattered:** long retreats fell from 70 to 3; time in reach
  held at 73% and fighters abreast rose from 96% to 97%. Swings fell slightly,
  from 710 to 685. The average nearest enemy was one centimeter closer.
- **24 against 24 scattered:** long retreats fell from 50 to 12. Very close
  encounters, under 1.1 meters, rose from 0.9% to 1.4% of measured samples.

**Live arena, December 26.** The player confirmed that the random backward
movement no longer appeared. This was a six-against-six run, not a matched
before-and-after test. The log shows fighters stopping during ordinary
give-ground windows. It also shows one defender travel about two meters
while actively repositioning against two opponents. That is a separate
pressure response, not a recurrence of the random retreat. Leave ordinary
retreat and formation rules alone unless the original symptom returns.

The run shows allies releasing swings against opponents engaged with the
player, but did not record an assignment through the new idle-assist rule.
In the clearest case of a teammate standing by, his effective weapon reach
was about 1.15 meters and the enemy was often 1.5 to 1.7 meters away.
He later joined when the enemy turned to attack him. One 1.2-meter sample
was near the release threshold; the rounded distance does not establish
why the assist was declined. The simulation confirms the already-in-reach
assist case; the live run shows the just-out-of-reach case is still open.

Among 394 recorded attack cancellations, 205 were for reach, 119 for
switching to an opening, 68 for incoming releases, and two for threat
visibility. The run logged 67 temporary opening attempts, not 67 hits.
These are counts of logged events, not rates for the whole fight. They
support working on good attack opportunities, not simply starting more
attacks or letting fighters strike farther.

For a fair live comparison, repeat the same arena setup and weapons. Count
matchups, attack starts, releases, and hits separately.

## 37. Known limitations and open problems

- **Repeated two-threat repositioning can pull a fighter out of reach.**
  A single step can be sensible while the sequence is not. Treat this
  separately from the line stepping back and from rejoining a group.
- **Nearby is not necessarily within weapon reach.** An idle short-weapon
  ally can be close to a player fight without a valid swing. Conversely,
  a fighter already in reach can still be busy defending or recovering.
  These are different reasons for seeming passive.
- **Crowding and opportunism.** Commitments can change too often in dense
  fights, while the line can still miss a favorable local push. Tune neither
  until the two-on-one cases are understood.
- **The player is a special case.** Human intent is inferred from movement,
  attention, and action; test player-assisted fights separately from AI-only
  fights.
- **Scope.** Terrain constrains individual steps but does not yet inform
  where the line forms. Cavalry, ranged enemies, and mixed forces are outside
  this infantry melee design.

## 38. The design in one paragraph

Fighters read positions, motion, and intentions on a map that doesn't turn
with them. They keep stable matchups and use the line to stand close enough
to fight without crowding. Under pressure, they choose a step and a heading
together, choosing survival over a slot. They prepare swings freely, guard
without abandoning their matchup, and commit to the release only when reach
and exposure allow it. The founding principle is that all these decisions
come from the actual fight as each fighter sees it.

## 39. Recommended next tests and design work

- **Separate positioning failures from timing failures.** Repeat the same
  two-on-one with a short weapon and a longer one, and with the ally already
  in reach and just outside it. For each missed opportunity distinguish
  no opponent, outside personal reach, line or route restriction, guarding
  or recovering, and a readied attack whose release is unsafe.
- **Sharpen the supported fighter's attack timing.** When the defender
  guards against, winds up at, or recovers from attacking the teammate, the
  supporting fighter should recognize whether there is a safe lane for a
  quick strike, a hold, or a feint. Measure how soon each attacker releases
  from a usable position. Keep defense available before release and do not
  redirect a swing already in flight. If the ally cannot find a usable
  position, test a short lane-safe step separately; do not shorten normal
  spacing or extend weapon reach to manufacture a swing.
- **Review the outnumbered defender separately, after supported attacks.**
  If repeated pressure steps make the defender lose fighting range even
  after both opponents are in view, compare holding, a lateral step, and
  continued retreat in that specific situation. Keep the real escape for
  an imminent flank or release. Do not reopen the fixed random retreat or
  retune ordinary formation spacing to solve this case.
