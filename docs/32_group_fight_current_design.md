# CombatAI Group Fight

## 01 | The design at a glance

**Goal:** A group should push and fight as a loose line, not as a collection of duels. Each fighter should cover a useful opponent, stay close enough to the others to help, and be able to fight or defend without rigid slots or forced camera locks.

<!-- diagram: overview -->

### The three decisions

- **Coverage:** Who is already fighting whom? Keep a viable primary, answer a real threat, and avoid joining an ally's fight while another opponent is free.
- **Position:** Where is the local front? Advance with nearby allies, stage around 1.5-2x weapon reach, and move toward the front again after a dart or separation.
- **Action:** What can I do right now? The duel brain chooses blocks, counters and strikes; it does not choose a new offensive target by itself.

### Scope and status

- **Implemented:** Managed arena Group Fight and qualifying foot-melee field Charge. The default suggestion/commitment path and native-shaped movement are covered here; legacy and fixed-target test modes use different selection rules.
- **Verified off-game:** 32 commitment and geometry regressions pass. Debug build `9f34238e` deploys `CombatAI.dll` into `Modules/BCCrBridge/bin/Win64_Shipping_Client/` with zero errors and four existing unreachable-code warnings.
- **Not verified in-game:** The post-ai143 build has not demonstrated a maintained line or the corrected 2v2 opening in Bannerlord. The diagrams are the intended behavior of the current code, not screenshots or success claims.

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
- **Approaching threat:** A non-engaged fighter favors an incoming enemy on a comparable route: distance up to `max(8 m, 1.35 x nearest candidate distance + 2 m)`, ignoring candidates claimed from outside the managed team. That is a preference, not a mutual lock. It obeys the share cap and ordinary switching confirmation.
- **Ordinary coverage:** Help an ally under sustained 2+ pressure, then favor useful free coverage or a viable incumbent. Free coverage has a near tier; lower-grade fallbacks can still start a long advance. Within a tier prefer the incumbent, then grade and stable ID. Grades cannot jump tiers.
- **Retain or peel:** A real ongoing action stays locked. Ordinary retention uses a 1.2 s write hold and contact hysteresis, but it cannot hide a nearby unanswered threat, an externally covered incumbent, or a target outside the local front. Ordinary upgrades need 0.9 s of intent; an excess attacker can peel without waiting when coverage is preserved.

Arbitration reserves live AI commitments, outside claims and temporary primaries. Ordinary sharing caps at two. If no legitimate suggestion remains, explicit **HOLD** releases offensive ownership and leaves the fighter available to support and defend.

## 05 | From the approach into combat

<!-- diagram: movement -->

### Advance and stage

- **Advance:** Blend intercept direction with local group forward. Slow leaders, spread laterally by current rank, and maintain a formation weight near contact. The arena advance cap is 14 m per local group; the field is not squeezed into that cap.
- **Front / band:** At the close gate (3x reach) use the target-relative standoff goal. Band radius starts at 1.75x reach and widens to 2x against an active swing. The nearby friendly line constrains the resulting goal before wall/body avoidance. The band is a desired range, not a physical guarantee when frontage, obstacles or threats conflict.
- **Dart:** A normal opening waits 0.8-2.0 s before stepping in. An accepted temporary opportunity or an existing swing can skip the wait. The smaller strike radius is reach-scaled; dart gets more forward room than band, but uses the same lateral corridor. Timer-based exit is no earlier than 2.2 s and waits for Approach.

### What actually holds the line

The close corridor constrains **both** staging and dart goals relative to nearby allies. This is not a larger orbit angle, and it is not a second movement command. The existing angle candidates, wall probes and clearance writer still execute. A committed swing is never steered to make the line look tidy.

## 06 | Local groups and recovery

<!-- diagram: recovery -->

### A local frame, not a formation slot

- Link nearby same-team managed foot fighters and the player within 7 m. Major disconnected groups get separate axes and depths. Other targetable enemies can influence the front without becoming members of a friendly charge group.
- The forward axis is directed toward the nearby enemy group before contact. Keep the prior axis once local contact starts (6 m enter / 8 m exit), so two overlapping groups do not suddenly reverse their line. Lateral is perpendicular to forward; depth uses the median friendly projection.
- Immediate left and right neighbors define a lateral reference; an edge fighter uses a 1.15 m offset from its neighbor. Ordinary contact clips the goal to about +/-0.65 m laterally and to a bounded depth interval (1.2 m back, 0.6 m forward in band, 1.8 m forward for a dart). These are moving constraints, never assigned positions.

### Rejoin without dropping defense

Beyond 6 m from the closest ally, rejoin along a nearby group edge; exit inside 3.5 m. An isolated fighter prefers a nearby larger group and is reluctant to change anchors. In contact, an ordinary pursuit outside the front is rejected or converted to a recovery move. A nearby threat is still eligible; an existing swing can finish. Targetless fighters use the existing behind-ally support goal when not rejoining.

## 07 | Attack, defense, and temporary commitment

<!-- diagram: actions -->

### Offense and defense remain separate

- To start a new managed attack, the FSM must have the **published live target**, an opening under its normal timing/range/view gates, and no active return-to-line restriction. The group wrapper advances the brain clock once; the nested duel FSM does not advance it again.
- HOLD and recovery can block and finish a committed action, but cannot start an opportunistic fallback attack. In managed scope dodge is reserved for player kicks, not weapon swings.
- Free facing remains allowed. Near a fight the matrix opponent is the ordinary aim reference, and a side attack can trigger defensive facing and a block without replacing the offensive commitment.

### Temporary opportunity

At engagement distance, a blocking primary can justify a short switch to an unblocked, in-view alternate inside 1.1x strike reach. The FSM must actually be ready. The planner checks frontage and availability, and reserves the primary throughout. A pending proposal changes neither movement nor the timer until the matrix publishes it.

The accepted attack window is 2.5 s. On hit, expiry or invalid target it completes an existing action before returning if the primary is still usable. Fresh threat/coverage/line conflicts can invalidate an unheld diversion. Normal cooldown is 4 s after a hit or 6 s otherwise. Ordinary target changes and returns do not themselves trigger an immediate dart.

## 08 | Evidence and acceptance

<!-- diagram: measurements -->

### What is known

The chart is **before this fix**, from the ai143 20v20. Around 12 s both sides still look line-shaped. By 60 s they occupy broad, deep footprints while enemies remain close to each other. That is consistent with isolated fights, not a maintained frontline.

### How to prove the new build

- **2v2:** Repeat both openings and play your fight normally. Look for `[MCCOVER]` on your opponent, then `[COMMIT]` on the other enemy when it threatens your ally. Check `[MCPUB]` to distinguish a proposal from a published target. A legitimate swing already in flight should complete first.
- **20v20:** Check line shape at first contact and at +10, +30 and +60 s. Compare friendly depth and nearest-ally distance with ai143; watch `[MCFRONT]` and `[NMOVE]` for return paths. Check that recovery does not suppress necessary defense or cause passive stalemates.
- **Other cases:** Check 6v6, a deliberate separation, a player look-away, and duel/spar smoke tests. Review `[TEMP]` through `[TEMP-END]` separately from normal swings; confirm no HOLD agent starts an uncommitted attack.

The prior default legacy-planner suite still has a documented baseline crossed-pair failure. The `-- suggest` suite covers the active path; green tests do not measure actual formation quality, shield blocks, or large field battles.

## 09 | Code map and open work

### Review by responsibility

- `ManagedChargeTargeting.cs`: mission sampling, player focus integration, pressure and candidates, path validation, `_owned` publication, `[MCCOVER]` and `[MCFRONT]`.
- `ManagedGroupTactics.cs`: engine-free focus, proximity groups, persistent forward axis, local depth/lateral interval, and rejoin geometry.
- `ManagedSuggestCommit.cs`: threat precedence, claim arbitration, retention, HOLD and temporary lifecycle. `ManagedChargeTargetPlanner.cs` supplies candidate data, grade/validation helpers and the legacy algorithm.
- `CombatAiOverrideComponent.GroupFight.cs`: uses local front and live matrix target for advance, band, dart, recovery and support; logs `[NMOVE]` / `[TACT]`.
- `CombatAiOverrideComponent.GroupTarget.cs`, `.Brain.cs`, and the root component: defender counts, FSM timing, attack gating and target-free defense. `AgentClearance.cs` retains wall, body, path and stuck handling.
- `tools/ManagedChargePlannerTest`: deterministic checks on linked production sources. Run `dotnet run --project tools/ManagedChargePlannerTest -- suggest`.

### What remains unfinished

- The local groups are distance-linked and can merge through a chain of allies. They are not yet persistent battle squads with route-aware split/merge, stable frontage slots, or a formation commander.
- Tactical labels mostly report the chosen movement. There is no complete authoritative squad-level state machine, shared advance/attack cadence, or coordinated relief plan.
- A player's focus is a geometric estimate, not verified intent or a line-of-sight test. The group frame and target filters need in-game tuning for long weapons, obstacles, flanks and real field-scale performance.
- The next milestone is **user-confirmed coverage and cohesion after contact**, not another claim of completion based on compilation alone.

**Background reading:** 28 (native charge), 29 (movement history), 30 (targeting history), 31 (pre-ai143 contract). This document supersedes their descriptions of player coverage and close movement.
