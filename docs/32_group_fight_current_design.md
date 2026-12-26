# CombatAI Group Fight

**24 Dec 2026:** the fighting-line layer in `39_battle_line.md` now decides
placement, matchups, close movement and no-shove behaviour once a group is
within 12 m. Where this document differs, 39 is current.

**22 Dec 2026 status:** `33_group_fight_player_guide.md` is the source for the
current design PDF and the full `ai147` playtest review. It distinguishes
shared rules, production behavior, and BattleBoard's approximate exchange
model. The historical ai143-ai146 cases below are background, not evidence
that the latest movement passes in-game.

## 01 | The design at a glance

**Goal:** A group should push and fight as a loose line, not as a collection of duels. Each fighter should cover a useful opponent, stay close enough to the others to help, and be able to fight or defend without rigid slots or forced camera locks.

<!-- diagram: overview -->

### The three decisions

- **Coverage:** Who is already fighting whom? Keep a viable primary, answer a real threat, and avoid joining an ally's fight while another opponent is free.
- **Position:** Where is the local front? Advance with nearby allies, close into reach without circling, and hold or realign next to teammates once engaged.
- **Action:** What can I do right now? The duel brain chooses blocks, counters and strikes; it does not choose a new offensive target by itself.

### Scope and status

- **Implemented:** Managed arena Group Fight and qualifying foot-melee field Charge. The default suggestion/commitment path and native-shaped movement are covered here; legacy and fixed-target test modes use different selection rules.
- **Verified off-game:** 60 suggestion/commitment regressions, exchange checks, and BattleBoard 8v8/20v20 smoke runs passed.
- **In-game, ai147:** In shielded 6v6 and 10v10, about 96% of close pair samples have a zero movement goal. The combat FSM is active, but managed AI feints are disabled. Post-contact movement and field parity are not accepted.

## 02 | Who owns what

**One fight, two cadences.** Planning samples the mission roughly every 0.30 seconds. Per-frame movement and action consumers use the published result without creating a second target authority.

<!-- diagram: pipeline -->

### Planning pass

- Sample live agents, position, velocity, side, action stage and previous intent. Managed agents use the matrix, unmanaged agents can supply native intent, and the human player supplies one inferred focus.
- Build friendly groups and a front reference. Use the same intent map to count claims, local pressure and existing fighting pairs.
- Build and path-check enemy suggestions. Distance, lead, facing, crossing and flank affect relevance; path validation has a budget. A suggestion is not a commitment.
- Apply per-fighter rules and arbitrate team claims. Publish accepted changes to `_owned`; confirm temporary changes only after publication.

### Per-frame execution

Movement uses the frame and matrix to propose **one** steering goal. The duel FSM consumes the live matrix target for offense and looks at side threats for defense. Native automatic selection keeps its own engine slot; it does not supply a managed commitment. No new native target or locomotion writer is introduced.

## 03 | Why the 2v2 went wrong

**ai143, second 2v2:** Player `#296` faced `#297`; `#297` was already targeting the player. Enemy `#298` targeted teammate `#299`, but `#299` joined the player's fight against `#297`.

<!-- diagram: pairing -->

At pass 29 (8.60 s), `#298` was **1.9 m** from `#299`, validated and marked `inc=1`. `#299` was not mid-swing. Nevertheless, `keep:melee-contact` returned before incoming ranking. Later engagement retention kept the same target until pass 317 (96.98 s). The external claim snapshot at pass 29 was empty.

### What changes now

- **One player claim.** Within 6 m the strongest local look alignment wins, with bias for a recent player hit. Focus changes need a 0.3 s confirmation and a margin when both options remain visible; a brief look away keeps coverage for up to 0.9 s. Leaving range or losing the target clears it. This is inference, not player lock-on or an AI order for the player.
- **Same signal on both sides.** That focus is an incoming intent to the opponent and an outside claim for the player's allies. The pressure and defender counts consume it too.
- **Answer first.** A validated immediate threat can override ordinary retention when the current opponent is not such a threat. If an attack is already in flight, finish it first. A player-covered target does not count as an uncovered opportunity for the teammate.

## 04 | From suggestion to commitment

<!-- diagram: decisions -->

### What wins and why

- **Present threat:** Incoming intent or a recent hit inside `max(3.25 m, 2 x reach)` is highest priority. The engaged incumbent can retain a 1 m exit margin. A real nearby threat may be answered even when someone else covers it.
- **Local relief:** A fighter not tied up in contact can cover an unclaimed attacker in a nearby 2v1 without the distant help timer. A player focus contributes pressure within its 6 m inference radius. Another teammate's reservation prevents duplicate relief.
- **Approaching threat:** A non-engaged fighter favors an incoming enemy on a comparable route: distance up to `max(8 m, 1.35 x nearest candidate distance + 2 m)`, ignoring candidates claimed from outside the managed team. That is a preference, not a mutual lock. It obeys the share cap and ordinary switching confirmation.
- **Ordinary coverage:** Help an ally under sustained 2+ pressure, then favor useful free coverage or a viable incumbent. Free coverage has a near tier; lower-grade fallbacks can still start a long advance. Within a tier prefer the incumbent, then grade and stable ID. Grades cannot jump tiers.
- **First contact:** An unassigned fighter with an uncovered, path-valid matchup in front prefers it over distant approach intent. The planner publishes the commitment; a defensive fallback is not an attack target. Once a fighter is ready to strike at the front, another enemy's targeting intent alone cannot peel it away.
- **Retain or peel:** Existing actions stay locked. A nearby unanswered threat, uncovered relief opportunity, or outside coverage can bypass ordinary retention. Frontage is a preference, not permission to erase valid commitments. Ordinary upgrades still need 0.9 s of intent.

Arbitration reserves live AI commitments, outside claims and temporary primaries. Ordinary sharing caps at two. If no legitimate suggestion remains, explicit **HOLD** releases offensive ownership and leaves the fighter available to support and defend.

## 05 | From the approach into combat

<!-- diagram: movement -->

### Advance and stage

- **Advance:** Group-led `Assemble`/`Advance`/`Rejoin`/`Contact` orders generally precede target commitment. Groups choose enemy groups and respond to an approach. Individual chase blends group forward and intercept direction as contact develops.
- **Front:** First contact anywhere along the group does not reverse the rest of the line. Fighters outside the close gate (3x reach) keep closing with a limited lane correction.
- **Fight:** Step into reach. Between exchanges, allow bounded press, give-ground, edge flanking, and formation-repair steps on real cues. Overextended outliers can pull back into a clear gap. The hold fallback still dominates in the in-game sample.

### What actually holds the line

The nearby line guides the closing step but yields if it would strand the fighter out of range or send it through the opponent. While an attack is in flight, the line does not issue a new closing or alignment step. The same wall/body avoidance remains in use. The 1.5-2x range idea is not a mandatory cycle; fighters move for position, reach, or pressure.

## 06 | Local groups and recovery

<!-- diagram: recovery -->

### A local frame, not a formation slot

- Proximity links use 4 m same-team chaining. Formation is separate: shoulder-to-shoulder fragments use relative teammate facing and positions. Each contiguous formation is an effective group; one covering the whole proximity group makes it complete.
- The biggest effective group is super-effective only if it exceeds all other effective groups combined. The straight contact line uses the two confronting super-effective groups, not outliers. If either side loses one, exchanges are local. The gold overlay isn't a movement command.
- The remembered movement frame is not a formation-facing rule. Neighbors define a lateral reference and fragments can face differently. Repair keeps the opponent in reach and in front of both the fighter's view and the joining line.

### Rejoin without dropping defense

Beyond 6 m from the closest ally, rejoin at a nearby group edge, facing nearby pressure while moving away if needed. The destination is at most 2.8 m from the nearest ally, so the 0.6 m stop tolerance fits inside the 3.5 m rejoin exit. Rejoin no longer revokes the offensive assignment.

A separated fighter can answer a validated, comparably close incoming opponent without first reaching the allied line. It follows that matchup rather than steering on the distant ally's frame, including after the ally makes contact. Nearby threats and existing swings still take precedence over regrouping. Targetless fighters use the existing behind-ally support goal when not rejoining.

## 07 | Attack, defense, and temporary commitment

<!-- diagram: actions -->

### Offense and defense remain separate

- To start a new managed attack, the FSM must have the **published live target**, an opening under its normal timing/range/view gates, and no active return-to-line restriction. The group wrapper advances the brain clock once; the nested duel FSM does not advance it again.
- HOLD and recovery can block and finish a committed action, but cannot start an opportunistic fallback attack. In managed scope dodge is reserved for player kicks, not weapon swings.
- Outside an attack, use free facing for the front and nearby threats. Keep the committed opponent inside the attack-start cone while closing in. From windup through release, steer directly at the published target; when the attack ends, resume free facing. A block can temporarily face the attacker without changing commitment.
- Intent and held windups do not veto an attack by themselves. A visible, in-reach release can be blocked without retargeting; a release not aimed by intent must be closely aligned to count. Managed group feint block-taps are disabled; duel and spar keep their existing behavior.

### Temporary opportunity

At engagement distance, a blocking primary can justify a short switch to an unblocked, in-view alternate inside 1.1x strike reach. The FSM must actually be ready. The planner checks path-validated options and availability, and reserves the primary throughout. A pending proposal changes neither movement nor the timer until the matrix publishes it.

The accepted attack window is 2.5 s and grants one quick opening if still safe. On hit, expiry or invalid target it completes an existing action before returning if the primary is still usable. Fresh threats or coverage can invalidate an unheld diversion. Normal cooldown is 4 s after a hit or 6 s otherwise. Bannerlord `[TEMP-STATS]` records confirmed melee hits; BattleBoard counts unguarded releases as a proxy.

## 08 | Evidence and acceptance

<!-- diagram: measurements -->

### What is known

In ai147 many fighters keep their targets and start attacks, but movement is mostly static once close. At or below 1.55 m, `[GPAIR]` records zero goal in 2,846/2,983 6v6 samples and 3,305/3,443 10v10 samples. This is sampled pre-FSM intent, not final engine movement. Compare proposed goal, post-FSM input and actual displacement before attributing every standstill to animation or navmesh.

The chart is from ai143. In the later ai144 and ai145 tests, a different failure appeared: shared contact rejected path-valid targets, entire ranks released assignments, and support movement broke the advance. In ai145 pass 34, multiple fighters had 18 valid paths and no eligible suggestion. The fix separates movement preference from target validity.

### How to prove the new build

- **2v2:** Repeat both openings and play your fight normally. Look for `[MCCOVER]` on your opponent, then `[COMMIT]` on the other enemy when it threatens your ally. Check `[MCPUB]` to distinguish a proposal from a published target. A legitimate swing already in flight should complete first.
- **20v20:** At first contact, check that free fighters commit, close, and swing rather than stand and track threats. At +10, +30 and +60 s, check whether a recognizable front still holds during exchanges. Watch `[MCFRONT]`, `[MCPUB]` and `[NMOVE]`.
- **Other cases:** Check 6v6, a deliberate separation, a player look-away, and duel/spar smoke tests. Review `[TEMP]` through `[TEMP-END]` separately from normal swings; confirm no HOLD agent starts an uncommitted attack.

The prior default legacy-planner suite still has a documented baseline crossed-pair failure. The `-- suggest` suite covers the active path; green tests do not measure actual formation quality, shield blocks, or large field battles.

## 09 | Code map and open work

### Review by responsibility

- `ManagedChargeTargeting.cs`: mission sampling, player focus integration, pressure and candidates, path validation, `_owned` publication, `[MCCOVER]` and `[MCFRONT]`.
- `ManagedGroupTactics.cs`: engine-free focus, proximity and relative-facing formation perception, contact geometry, and guard/facing gates.
- `ManagedGroupCoordination.cs`: group opponent, opening orders, formation memory, relief, repair, exchange footwork, and active-pair clearance.
- `ManagedSuggestCommit.cs`: threat precedence, claim arbitration, retention, HOLD and temporary lifecycle. `ManagedChargeTargetPlanner.cs` supplies candidate data, grade/validation helpers and the legacy algorithm.
- `CombatAiOverrideComponent.GroupFight.cs`: uses local front and live matrix target for advance, close, hold, align, retreat under pressure, and rejoin; logs `[NMOVE]` / `[TACT]`.
- `CombatAiOverrideComponent.GroupTarget.cs`, `.Brain.cs`, and the root component: defender counts, FSM timing, attack gating and target-free defense. `AgentClearance.cs` retains wall, body, path and stuck handling.
- `sim/BattleBoard`: linked perception/coordination/targeting plus 2D adapters and a separate timed ready/hold/release/block/recover model. It does not execute the production attack FSM or prove hit timing.
- `tools/ManagedChargePlannerTest`: deterministic checks on linked production sources. Run `dotnet run --project tools/ManagedChargePlannerTest -- suggest`.

### What remains unfinished

- The local groups are distance-linked and can merge through a chain of allies. They are not yet persistent battle squads with route-aware split/merge, stable frontage slots, or a formation commander.
- Tactical labels mostly report the chosen movement. There is no complete authoritative squad-level state machine, shared advance/attack cadence, or coordinated relief plan.
- A player's focus is a geometric estimate, not verified intent or a line-of-sight test. The group frame and target filters need in-game tuning for long weapons, obstacles, flanks and real field-scale performance.
- The next milestone is **user-confirmed coverage and cohesion after contact**, not another claim of completion based on compilation alone.

**Background reading:** 28 (native charge), 29 (movement history), 30 (targeting history), 31 (pre-ai143 contract). This document supersedes their descriptions of player coverage and close movement.

## Appendix | Future design plan (Dec 2026, pre-WAIO)

WAIO (Warband AI Overhaul) is unreleased for months and its author shares no
code yet. Its published mechanics and the user's design converge on a layered
architecture; record it here as the agreed direction. Full reference-notes in
`34_warband_ai_reference.md`; the whiteboard simulator (`35` / `sim/`) is the
first deliverable.

**The author's movement is a from-scratch system built after decoding
Warband's engine — one owned movement layer, no native interference. In
Bannerlord we additionally own facing/camera control, which WAIO does not
use.**

Dependency order — each layer needs the one below it:

1. **Geometric perception (foundation).** Per agent: where friends are
   (shoulders, gaps, distances), where the friendly line is, where the enemy
   line is, and the **line of contact** — where the sides actually meet and
   how it is moving. Consequence evaluation: if I push forward or turn to
   block, whose reach does my flank or back enter; if I give ground, do I
   open a gap. A straight contact diagnostic and local exposure checks now
   exist; richer consequence prediction is still open.
2. **State/brain.** Aggression driven by local balance, losses and wounds;
   awareness with capacity and memory scaled by skill. Meaningless without
   layer 1 — "push" is undefined unless the agent knows what pushing costs.
3. **Movement execution.** One owned movement system translating decisions
   into motion; facing control (free look bounded to the matchup, direct aim
   in attack) is our extra leverage.
4. **Combat decisions.** Attack/defense timing; the most mature layer today.

The present target/commitment system sits across layers 2-4 and stays. What
changes: movement stops being timer/rule-driven and becomes state-driven on
top of real perception.
