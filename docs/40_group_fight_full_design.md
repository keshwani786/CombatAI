# CombatAI Group Combat — Complete Design

## How to read this document

This is the full design of the group combat system: what fighters perceive,
how they choose targets, how the line forms and moves, how individuals move
and look, how they attack and defend, and what is known to work or not work.
It is written at the design level — the reasoning and the rules, with the
tuning values that shape behavior. It is the single reference document; older
design notes are historical background.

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
line is not rigid: there are no assigned slots in the ground, no exact
positions. The line bends, drifts, compresses and stretches. What matters is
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

**Battle rhythm.** A fighter who is baited by a held attack, or hit through
his guard, gives ground for a moment — and the fighters beside him give a
little with him, so no hole opens. The line may bend backward but never
retreats forever; each fighter has a limited budget of ground he will give.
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
moments. Between snapshots, individual fighters execute; they do not re-plan.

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
steps of each other chain together into a group. Groups are soft — they form,
merge, and dissolve as the battle moves. They are not permanent squads with
commanders; they are simply "the fighters close enough to act together right
now."

**Formations** are stricter. Within a group, a formation fragment is a chain
of fighters who face roughly the same direction, stand within chaining
distance, and are at roughly the same depth along their shared facing. The
facing used here is each fighter's real look direction — a formation is
something fighters *do*, not something they are told. A sideways gap wider
than about two meters breaks the line at that point, splitting the fragment
in two.

A group whose members are mostly in one formation fragment is a formed group;
a group fragmented into pieces is not. This distinction matters because the
organized clash — two lines meeting — only exists between formed groups.
Everything else is local skirmishing and is handled locally.

**The line of contact** is where two formed groups actually meet. It is found
by looking at every engaged pair across the two groups — enemies close to
each other and facing each other — and fitting a line through the midpoints
of those pairs, trimming outliers so one stray pair cannot distort it. The
border bends and moves with the real fighting. It is a description of what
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
- **The ground** (in the game itself): how far he can move in each direction
  before something stops him, probed continuously in a ring around him.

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
closing fast enough to arrive within about a second, and at least loosely
oriented toward the fighter. The orientation bar is deliberately low for a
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
Second, **pressure is not a target**. The fighter's committed opponent does
not change because someone is approaching. Pressure shapes where he looks,
where he steps, and what he blocks — never who he is fighting. Target changes
go through the commitment system, with its own much slower rules.

---

# PART III — WHO FIGHTS WHOM: THE TARGET SYSTEM

## 7. Suggestions and commitments

The target system is built on a deliberate separation between **suggestions**
and **commitments**.

A suggestion is information: "these enemies near you are relevant, and here
is how suitable each one is." Every fighter carries a small set of
suggestions — usually at most three meaningful ones — built from the shared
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

- **In-flight actions are sacred.** A swing, a held attack, a block — once
  started, they finish. Nothing retargets mid-action.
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
  fight that already has two.
- If even that is impossible, the fighter takes an explicit **hold**: he
  stays available, supports, defends, and waits for the picture to change.
  A fighter in hold never starts opportunistic attacks — he is a reserve,
  not a loose cannon.

## 12. The temporary quick switch

One deliberate exception to commitment stability exists: the brief
opportunistic switch. If the committed opponent is hiding behind a held
block — untouchable for the moment — or if a neighboring enemy is wide open
(busy with someone else, unable to guard), the fighter may take one fast
swing at the alternative and come back.

The rules are strict:

- never while the fighter's own swing is in flight;
- the alternative must be close — within easy reach — and preferably a free
  enemy, so the switch does not create a pile;
- the window is short — about two and a half seconds — and ends immediately
  if the hit lands, the target becomes invalid, or the window expires;
- afterwards there is a cooldown of several seconds;
- the primary commitment is reserved throughout — the rest of the team still
  treats it as covered, so the switch does not cascade into retargeting;
- returning to the primary is part of the switch, not a new decision.

The key insight behind this design is that the quick switch is a *bounded
individual action*, not a coordinated maneuver. An earlier version let the
combat layer demand switches through the planner; it created oscillating
2v1 piles that tore stable fights apart dozens of times per round. In the
current design the switch is a small deviation with a guaranteed return,
which is why it can be allowed at all.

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
deliberately **not** a formation in the strategy-game sense. There are no
fixed slots in the ground, no exact positions, no rigid shape. Instead, the
line is defined by relationships: who stands beside whom, roughly how far
apart, and roughly at what depth relative to the enemy.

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
- **Contact**: as the front edge reaches engagement range, the fighters
  spread sideways into their final lateral arrangement. This is where the
  line truly appears — each fighter claims a place along the front rather
  than stacking behind the man in front.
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

Lateral spacing aims for roughly one to one and a half meters between
neighbors — close enough to support, wide enough to swing. The line compresses when outnumbered
(accepting closer spacing to avoid being flanked) and stretches when
outnumbering (to envelop).

## 17. Modes of the line

The line as a whole has modes that change what individuals do:

**Hold** — the normal state. Fight from the line, keep spacing and depth,
let matchups play out.

**Push** — the group has a clear local advantage: it outnumbers the enemy
front, or the enemy line is broken. Fighters close past normal reach depth,
press their opponents, and accept more crowding to finish fights. Push is
not a charge — it is the whole line leaning forward together.

**Give ground** — a localized reaction, not a mode of the whole line. When a
fighter is baited or hit through guard, he gives a step or two of ground.
His immediate neighbors ease back fractionally with him, so the line bends
rather than opening a hole. Crucially, give-ground is **budgeted**: each
fighter has a limited amount of ground he will concede over time. Once the
budget is spent, he stands and fights even when baited. This is what stops
the line from being kited backward forever — the earlier failure mode where
a patient enemy could walk the whole line back across the field.

**Rejoin** — a fighter separated from the group — by knockback, pursuit, or
bad luck — abandons whatever he is doing and returns. Rejoining outranks
nearly everything except answering an immediate attacker. A fighter who is
back with the group is worth two alone; this is also why targeting grades
down far chases, so separations rarely happen in the first place.

## 18. Relief and rotation within the line

Because the line is shared, individual trouble becomes collective business:

- A fighter under sustained 2v1 pressure is visible to his neighbors. The
  nearest free or winning neighbor shifts laterally toward him — relief
  arrives along the line, not by someone charging across the field.
- A badly outmatched fighter — low health, shaken, or simply losing — can
  rotate: he yields depth, a healthier neighbor or a reserve steps into the
  matchup, and he recovers behind the line. Rotation is slow and deliberate;
  mid-swing it is impossible.
- Reserves — fighters in hold with no valid matchup — stand a step behind
  the line near the center of trouble, ready to rotate in or reinforce a
  collapsing section. They are the line's depth, and they are why the
  sharing cap in targeting does not waste manpower.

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

The design therefore treats every significant movement as a **joint
step-and-look plan**: a candidate step is always evaluated together with the
facing it implies, and a facing request is always checked against the
positions it would expose. There is no such thing as a movement decision
made in ignorance of facing, or a facing decision made in ignorance of
position.

## 21. Where a fighter wants to stand

In an ordinary one-on-one fight within the line, the ideal standing position
is:

- at a comfortable striking distance from the opponent — roughly most of
  weapon reach away, not pressed against him;
- roughly abreast of line neighbors, as in Part IV;
- with no second enemy behind or beside the fighter outside his view;
- close to friends rather than isolated.

When the matchup is favorable — the opponent retreats or is overwhelmed —
the fighter closes in, pressing toward the opponent rather than waiting at
reach. When the matchup is unfavorable or the opponent is holding a threat,
the fighter gives a little ground — within the budget described in Part IV.

## 22. Pressure repositioning: the 2v1 escape

When a second enemy becomes a real threat — approaching fast or already
close — the standing-position logic is replaced by pressure repositioning.
The fighter evaluates a fan of candidate steps around himself: short steps
in several directions, at one or two distances. Each candidate is scored as
a *position plus a facing*, jointly:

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
the geometry better. What the facing never does is snap fully onto the
newcomer and hand the original opponent a free back. That exact behavior —
the blind rear turn — was the failure seen in live testing that motivated
this entire subsystem.

**Positions near friends score better.** The natural resolution of a pinch
is to slide toward support: a step that moves the fighter toward the nearest
friendly fighter both escapes the pinch and creates a 2v2. A step away from
everyone, even if geometrically safe, scores lower.

**Steps that improve the pinch are preferred over standing still — but a
step that worsens exposure is worse than not stepping at all.** If no
candidate step is safe, the fighter holds position and defends. Standing
still in a bad position is sometimes correct; stepping into a worse one
never is.

## 23. How facing behaves moment to moment

Outside pressure repositioning, facing follows a clear priority:

1. **When attacking**, the fighter looks where the swing requires — at the
   committed opponent, with the small offsets each attack type needs.
2. **When guarding or defending**, the fighter looks at the attacker — and
   here the one deliberate facing exception exists: the guard direction is
   *blended* with the joint threat-coverage direction. The fighter turns
   enough to defend, but no more than needed, keeping as much of the rest
   of the threat picture in view as the defense allows.
3. **When free**, the fighter looks at the committed opponent — not loosely
   in his direction, but at him, tracking him as he moves. An uncontested
   matchup means undivided attention; the earlier failure where a fighter
   stared at empty space while his opponent circled came from facing rules
   that tolerated stale bearings, and that tolerance is gone.
4. **Under pressure with no guard need**, the fighter watches the pressure —
   again blended, never blind.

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
- A step stops early if the world changes: a body enters the corridor, the
  threat picture shifts, the opponent disengages. Every step is a
  hypothesis, retested every frame.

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

A committed matchup is a small state machine played against the committed
opponent: approach, threaten, strike, recover — with defense woven through
it. The design goals for one-on-one fighting are unchanged from the duel
research that preceded the group work: the fighter should attack with
timing, defend with anticipation, and never act like a button-presser
swinging on cooldown.

In group combat, everything in this part operates under one additional
constraint that did not exist in duels: **every attack decision is made
against the background of the threat picture.** A swing that would be
correct in a duel can be suicide in a melee.

## 27. When the fighter attacks

An attack starts only when all of these hold:

- **The matchup is stable.** No attack begins while the commitment itself
  is in question, while a defensive emergency is unresolved, or while the
  fighter is mid-repositioning under pressure with nowhere safe to swing
  from. A fighter sliding out of a pinch does not start swings at his old
  opponent from the middle of the slide.
- **The opponent is reachable.** In range or nearly so — attacks begin in
  range or as the natural culmination of closing, never as a hope that the
  opponent will still be there.
- **The swing will not expose the fighter's back beyond tolerance.** Aiming
  at the committed opponent turns the fighter a certain way; if that turn
  opens the back to a close, live threat, the attack is vetoed. This check
  — "who hits me if I commit to this swing?" — is the single most important
  attack gate in group combat and has no equivalent in dueling.
- **The moment is right** — the ordinary duel logic of timing, openings,
  and initiative, including the tempo rules that prevent perpetual
  hesitation and perpetual aggression alike.

An attack veto is silent and cheap: the fighter simply does not start, and
the next frame asks again. Vetoes are never answered by retargeting — only
by waiting, repositioning, or defending.

## 28. The attack itself

Once begun, an attack is committed physics: the windup, the release, the
follow-through. In-flight attacks are sacred — nothing interrupts them,
nothing retargets them, exactly as in the targeting rules. If the world
changes during the swing, the response comes *after*: in the recovery, in
the guard that follows, in the next positioning decision.

Held attacks — windups deliberately paused to bait — are part of the
vocabulary. They are used sparingly, because a held attack is also a held
vulnerability in a melee, and the same exposure logic that gates starting
an attack also weighs holding one.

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
physical before it is tactical: he gives ground, a step or two, involuntarily
flavored but deliberately shaped. The step back is chosen like any other
step: away from the attacker, never through bodies, never into a worse blind
spot. Neighbors ease with him, as described in the line design, and his
give-ground budget accrues.

A fighter at the end of his budget stands and fights even when hurt. The
alternative — endless retreat — was worse: it dissolved lines, isolated
individuals, and turned every bait into ground conceded across the whole
front.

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

When the enemy formation dissolves — when there is no longer a front to
hold against — the design's center of gravity shifts from coverage to
concentration:

- Free fighters no longer wait for the coverage rules to assign them;
  joining existing fights becomes attractive in itself, within the sharing
  cap.
- The line relaxes. Depth and spacing rules loosen because there is no
  enemy line to mirror; what remains is the anti-pinch logic, which never
  relaxes.
- Chasing restraint remains in force even here. The battle is finished by
  concentration, not by every fighter sprinting after a different runner.

The transition is graded, not binary — it follows from how broken the enemy
is, so a half-broken enemy produces a half-relaxed line rather than a mode
flip.

## 33. Losing gracefully

The symmetric case matters as much: when *our* side is breaking, fighters
should contract toward each other. Lone fighters rejoin, fragments merge,
spacing compresses, and the give-ground budget tightens — survival depends
on mass. The design intent is that a losing group should visibly bunch up
and fight back-to-back-ish (not literally — backs are never exposed — but
in a tight knot of mutual support) rather than scattering into individual
last stands.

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
assert specific designed behaviors. These are the executable form of this
document: when the design changes, the scenarios change with it.

**Live play.** The final arbiter. The simulator cannot measure how the
fight *feels*, and several important failures (the blind rear turn, the
stale-bearing stare, the movement freeze) were found only in live play and
only then reproduced in the simulator.

## 36. Current measured state

As of the current build, in the simulator's standard scenarios:

- Line cohesion (time spent abreast of neighbors) is above ninety percent
  in even-line battles.
- Rear exposure — a close enemy in the deep rear arc — is down to a few
  percent of fighter-time, from roughly a quarter of fighter-time before
  the pressure-repositioning design.
- The cost of the new caution is measurable: fighters spend somewhat less
  time in reach of an opponent than before, and commitment churn has
  increased in crowded battles — instability the design does not want, now
  visible in the metrics.

Live testing has confirmed: the movement system works (fighters genuinely
step, turn, and reposition), threat awareness fires early enough to act,
and rear approaches now produce sliding repositioning rather than blind
turns. Live testing has not yet confirmed the newest joint step-and-look
build at the time of writing — that is the immediate next validation.

## 37. Known limitations and open problems

The design is honest about what it does not yet do:

- **Repositioning can be too cautious.** Because exposure vetoes are
  absolute, a fighter in a crowded melee can find nearly every step vetoed
  and freeze in place even when some movement would clearly help. The
  design intends exposure as a cost to be weighed; the current tuning often
  treats it as a wall. Rebalancing this is active work.
- **Churn under crowding.** In dense battles the commitment system
  redistributes more often than it should. Partly this is real — crowded
  pictures genuinely change — and partly it is the stability rules being
  thinner than the noise.
- **Formation adherence versus opportunism is tuned conservatively.** The
  line sometimes holds when a quick local collapse of the enemy would
  reward aggression. The give-ground budget, the push thresholds, and the
  line-fit grades are all knobs with known directions but unproven values.
- **The player is a special case everywhere.** Threat orientation
  thresholds, focus inference, approach estimation — all treat the human
  differently from AI because humans move and feint differently. This is
  correct and deliberate, but it means the design's behavior against
  AI-only battles and against player-involved battles is not the same, and
  both need separate validation.
- **Terrain is thin.** Elevation, obstacles, and walls exist in the
  movement layer (a fighter cannot step through a rock) but not in the
  tactics: the line does not yet think about where the ground is good.
- **Ranged enemies, cavalry, and mixed forces are outside the design's
  current scope.** Everything here is infantry against infantry at melee
  scale.

## 38. The design in one paragraph

Fighters perceive the battle as positions, motions, and intentions — their
own and everyone else's — on a personal map that does not rotate when they
do. They commit to opponents through rules that value stability, coverage,
and the line's shape, and they hold those commitments through noise. They
stand and move as a line: abreast, spaced, bending under pressure but
never breaking unless the enemy breaks first. When threatened from two
sides they abandon decorum and save themselves — stepping out of the
pinch, watching both enemies, sliding toward friends. They attack only
when the swing will not kill them, defend without forgetting who they are
fighting, and give ground within a budget. And every one of these
behaviors is a consequence of spatial reasoning about the actual fight —
not of scripts, roles, or fixed patterns — because the design's founding
principle is that everything must come from the map.
