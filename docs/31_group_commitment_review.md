# 31 - Group commitment review and current contracts

Historical review of the ai143 build. See `32_group_fight_current_design.md`
for the subsequent player coverage, threat precedence and close-front changes.

Scope: response4 in Downloads/read.txt; managed arena Group Fight and
foot-melee field Charge. Reviewed research/29-30, the ai142 findings,
snapshot/path validation, suggestions/arbitration, publication, the group
consumer, duel/brain attack entries, movement/facing and mission tick order.
This is not an audit of unrelated political-bridge or LogTool code.

## Contracts

1. `_owned` is the published active combat target. The native target bank
   does not assign managed intent; defensive facing never changes `_owned`.
2. Targeting intent and physical engagement are distinct. Engagement enters
   inside max(3.25 m, 2x weapon reach), exits 1 m farther out, and clears on
   target change, blocked path or invalid target. Small intent/spacing
   fluctuations do not release an existing fight.
3. An in-flight FSM action is held as well as an engine AttackReady,
   AttackQuickReady or AttackRelease. Matrix changes cannot redirect a
   swing before its action stage becomes visible to the engine.
4. Priority ordering is lexicographic: tier, incumbent preference, grade,
   stable ID tie break, for both suggestions and arbitration.
5. Published incumbents remain reserved until their actor changes or
   releases them. Temporary primaries are additional unique reservations.
   Moving a reservation within a pass does not double-count its owner.
6. Ordinary improvements must persist 0.9 s. A clearly better approach
   must save 1.5 m, improve grade 35%, be non-flanking and not worsen
   crossing cost. Close incoming threats can interrupt an approach;
   distant reciprocal assignments cannot force a combat lock.
7. A pile can release an excess fighter toward a nearby free target, but
   preserves a deterministic keeper, preferring a physically engaged
   reciprocal fighter. Never cancel an existing swing to peel.
8. Explicit HOLD releases the commitment. The nearest-enemy FSM fallback
   is defensive awareness only, not permission for a new attack. Attack
   starts, initiative, range checks and counter/riposte paths require the
   live matrix commitment. Existing actions may finish.
9. The group wrapper advances the brain clock once; the nested duel FSM
   does not advance it again. Duel/spar keep their existing clock path.

## Temporary attack lifecycle

- The primary must be blocking at engagement distance. The alternate must
  be a validated suggestion, not blocking, inside 1.1x strike reach and
  within the current view cone (dot >= 0.65).
- The actor's FSM must be in Approach, past the real think/initiative
  gates, with no committed defense, dodge or in-flight attack.
- Proposal and publication are separate. Only accepted publication starts
  the 2.5 s window and exposes `IsTemporaryTarget` to movement. Rejection
  cancels the proposal and adds a short retry delay.
- Hold both active and primary claims while temporary. End on hit, expiry
  or death; finish an existing swing. Reserve the primary until its return
  is actually published. If the primary is no longer valid/reachable,
  resume ordinary arbitration.
- A successful hit costs 4 s cooldown; other endings cost 6 s. Logging
  distinguishes accepted `[TEMP]`, rejected `[TEMP-CANCEL]`, and completed
  `[TEMP-END]`.

## Movement and defense

- Initial contact, ordinary changes and return to primary initialize a
  band wait. Only an accepted temporary attack or an existing swing
  bypasses that wait. Recovery is not itself an in-flight swing.
- Weak 4.5 m-neighbor depth/spacing corrections persist in the staging band
  and remain bounded to the 1.5-2x reach band. They do not steer an active
  strike away from its target. Existing orbit angles, scoring and wall
  clearance are unchanged.
- Targetless fighters support behind a nearby ally instead of moving into
  the ally centroid. Without allies they hold defensive distance, not
  initiate a new chase. The field line no longer squeezes a whole army
  into the arena's 14 m width cap.
- Free facing remains allowed. The existing primary/side-threat defense
  and player-only kick dodge restrictions stay intact. This patch does
  not introduce camera locking or make defensive looks into commitments.

## Verification

Validation results (Dec 19):

- All 23 suggestion/commitment regressions pass, including 100 noisy
  planning passes with twenty incumbents and reversed input order.
- Roslyn compiler check and Debug game build succeed with zero errors.
  Four existing CS0162 warnings remain in native-write-disabled branches.
- Debug output deploys CombatAI.dll to the BCCrBridge module bin folder.
- No Bannerlord combat session has been run on this build.

`tools/ManagedChargePlannerTest` links the production planner and
`ManagedSuggestCommit` sources. `-- suggest` runs deterministic multi-pass
regressions without game assemblies. Engine liveness, block stage and
attack opportunity are sampled through callbacks; the tests do not claim
to simulate Bannerlord physics, camera, action channels or pathfinding.

Regression cases cover the old 15 m 2v2 oscillation, physical engagement
hysteresis, blocked targets, committed swings, grade noise and strict
priority tiers, published incumbent reservations, safe peeling, explicit
HOLD, and temporary proposal/publication/return/cooldown accounting.
The existing default legacy-planner suite fails at "crossed pair resolves
in one team plan" (actual 10,11; expected 11,10). A clean HEAD copy of its
sources reproduces the same failure. The legacy planner is unchanged;
that older suite is not reported as passing.

In-game acceptance:

- 2v2: inspect actual matrix changes, not camera turns or repeated log
  suggestions. No repeated player/opponent alternation without a real
  nearby threat, invalid target or sustained better approach.
- 20v20: inspect per-agent commitment changes, unique/free enemy coverage,
  pile releases and support positions. Do not interpret total commits as
  a standalone success metric.
- Confirm an initial band phase, then band/dart cycles; temporary attacks
  alone should skip the wait. Check `[TEMP-CANCEL]` separately from expiry.
- HOLD agents must still block primary/side releases and evade only player
  kicks, without starting new attacks. Verify facing permits actual
  blocks, not merely that a defend flag was emitted.
- Repeat plain duel/spar smoke tests to protect their established behavior.

## Still incomplete

- Local friendly-group clustering and shared/cached line layouts.
- Authoritative tactical decisions (current labels describe movement).
- Support gap selection, multi-group recovery and frontage allocation.
- Directional filtering of genuine side-attack trajectories and broader
  side-enemy visibility policy. Target-free defense itself is intentional.
- Full-scale field performance: several mission scans/per-agent sorts
  remain; this patch is not benchmarked for hundreds of agents.
- Arena teams much larger than the tested 20 still need multi-rank/local
  frontage handling; the arena-only width cap can compress such groups.

Compilation and deterministic regressions are not user confirmation of
combat/formation quality. The previous claim that the entire design was
implemented was incorrect.
