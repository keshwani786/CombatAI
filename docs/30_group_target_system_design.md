# 30 — Group target system design: suggestion → commitment (+ temporary quick switch)

Status: partially implemented, pending in-game verification. Sections 1-5
record the original spec, and section 6 records the first implementation.
For the current commitment/publication/FSM contract and response4 fixes,
read `31_group_commitment_review.md`; the earlier implementation notes are
historical, not proof that the full design is complete.

## 1. User spec (from the prompt, verbatim intent)

- The target system becomes INFORMATION, not a binding assignment: when the
  agent pushes it sees nearby targets / targets that are in formation or
  close to each other (a scattered lone enemy vs an enemy group). The agent
  decides: fight a lone enemy if close, or proceed with the main fight with
  its friends — so agents form up with their team instead of scattered
  chasing a sticky target.
- When the line meets, the agent gets the info: which enemy is in front and
  the enemies on both sides of that target if any. It then picks a target.
- The current target-system rules are reused: if an enemy is targeting me →
  I should target him (mutual); if a friendly is targeted by 2+ enemies for
  more than 5 s and I am near and can help → help; if a free target (an
  enemy not targeted/committed by any friendly) is nearby → prefer him over
  joining a 2v1.
- The line between suggestion and commitment stays blurred: distance, front
  arc, the rules above, formation priority shape the choices — but the
  agent still commits by itself. The agent must know its surrounding
  friends' targets/commits.
- Candidate list: generally not more than three (position limits things).
- After committing: get into combat range and fight; remember the primary
  target; may switch to a side target if the FSM layer demands it; can be
  attacked from the side; must come back to the primary target quickly if
  he is alive.
- While fighting/engaging, try not to let non-target side enemies go out of
  view — but this must not stop the agent from engaging; the agent should
  still take risks and attack its target (unlike the previous threat build).
- Formation priority during the push: the target system must also factor
  formation — the agent prioritises its place in the push; the push must
  not be scattered chasing targets (movement side: research/29).

## 2. Architecture

```
battlefield snapshot ──► target service (planner-derived suggestions, ~3/agent)
                             │
                             ▼
                    agent commitment (its own decision, rules + hysteresis)
                             │
                             ▼
                    commitment registry (who committed to whom; arbitration)
                             │
                             ▼
                    movement / facing / combat FSM (existing layers)
```

- The target service keeps the planner's existing data (distance, front
  arc, approach cost, path validation, incoming, crossing, pile, backline)
  but emits per-agent SUGGESTION lists instead of enforced assignments:
  best frontal candidate + left/right flank candidates, tagged lone/grouped,
  free/claimed, targeting-me, formation cost.
- The agent commits by itself using the reused rules (mutual, free-first,
  5 s help, front arc, distance, formation priority).
- Centralized arbitration resolves duplicate claims on the same free enemy
  (better approach wins; the loser picks its second candidate, holds, or
  supports) — it does not choose everyone's target.
- Commitment phases (approaching / engaged / temporarily interrupted /
  recovering) + stickiness at melee contact + cooldowns replace the
  planner's enforced stickiness; the planner's joint/exchange machinery
  becomes the arbitration layer.
- Primary vs temporary: the agent keeps PrimaryTarget / TemporaryTarget /
  DefenseThreat as distinct concepts; side threats are defended
  (target-free defense — see the side-threat scan fix) without changing the
  primary; the primary is restored quickly when the temporary action ends.

## 3. Temporary quick switch (user rule, Dec 15)

The old FSM demand-switch layer (MaybeDemandSwitch / RequestSwitch
excursions) stays conceptually, but in this design there is NO separate
demand layer: the brief target switch is part of the agent's own commitment
decision.

- Trigger example: the committed target HOLDS A BLOCK (ActionStage.Defend /
  DefendParry) — the agent does a quick switch to another suggested
  candidate for a brief moment (~2–2.5 s), strikes it if it can, then
  returns to the primary commitment (if still alive/valid).
- This is the "temporary combat target" from the design doc (§10) — an
  individual action, no multi-agent coordination or exchange required.
- Guardrails (from the old excursion machinery + ai138 lessons):
  - never switch while own swing is in flight (AttackReady/AttackQuickReady/
    AttackRelease);
  - cooldown ~4 s (SwitchDemandCooldown);
  - candidate must be a validated nearby suggestion (≤ ~4 m, e.g.
    SwitchCandidateMeters) — prefer a FREE candidate so the switch does not
    create a 2v1 pile;
  - window ~2.5 s (SwitchExcursionSeconds), ends early on a hit on the
    switch target (the old "completed-by-hit -> normal rules resume");
  - the planner stability rules stay in force — the switch is bounded and
    returns to the primary, it does not force JointPick globally.
- Why the old layer was disabled (ai138): the FSM demand forced JointPick,
  bypassed every planner stability rule, deliberately created 2v1 piles in
  a fight whose correct shape was stable unique pairs, the anti-pile peel
  yanked the teammate and the mirror demand fired back — 77 demand events
  in one arena round; the 36 s stretch with zero demands was perfectly
  stable. In the new model the quick switch is a bounded temporary
  commitment, not a forced planner override.

## 4. What already exists and is reusable

- `ManagedChargeTargeting`: `_lastSnapshots` per-agent Candidate options
  (graded, validated), `CandidateTargets(agent, max)` (best-first, current
  excluded), `RequestSwitch(agent, targetId, seconds)` / `_excursions` +
  `ApplyExcursions` (bounded excursion, completed-by-hit), `RequestSwitchFor`.
- `CombatAiOverrideComponent.GroupFight.cs`: `MaybeDemandSwitch` (disabled,
  `SwitchDemandEnabled=false`), constants `SwitchExcursionSeconds = 2.5f`,
  `SwitchDemandCooldown = 4f`, `SwitchCandidateMeters = 4f`,
  `SwitchStallReason` diagnostics.
- Planner rules to reuse as commitment rules: mutual pair, free-target
  preference, anti-pile peel, 5 s pressure/help, front arc, crossing
  penalty, backline detection.

## 5. Open points for implementation

- Where the suggestion list is built (planner pass already computes graded
  candidates — reuse it, ~3 best).
- Whether the commitment registry reuses `_owned` (matrix) or a new
  structure; the matrix is the current single source of truth.
- How the 5 s help rule is measured (sustained local pressure vs raw
  assignment count — the design doc refines it to time-weighted local
  pressure; decide when implementing).
- Logs to add: `[SUGGEST]`, `[COMMIT]`, `[TEMP]` (switch start/end/reason).


## 6. IMPLEMENTED (Dec 15, build pending user test)

- `ManagedSuggestCommit.cs` (new): the suggestion->commitment layer, called
  per team in `ManagedChargeTargeting.PlanAndPublish` when
  `CombatAiState.ManagedSuggestCommit` is on (default ON; `combatai.suggest
  on|off`; off = legacy managed planner). Joint/exchange machinery is skipped
  in this mode (arbitration replaces it).
  Fixed rules: JointPick (legacy excursion), temp-switch state, Held,
  mutual (CurrentIncoming), HoldActive, melee-contact stickiness (exposed
  exception). Free fighters: ranked suggestion list with tiers -- help
  (candidate attacks an ally under 2+ local attackers for >= 5s, within
  HelpMeters) > free (unclaimed by teammates, near) > incumbent/grade;
  flank formation penalty 0.8; lone-enemy bonus 0.15. Centralized
  arbitration: best score claims first, losers take next suggestion, share
  the best candidate only when everything is claimed.
- Temporary quick switch: target holds a block (Defend/DefendParry) within
  5m -> switch to a nearby (<=4m) suggestion (prefer free), window 2.5s,
  cooldown 4s, ends on window/hit/death -> returns to the primary (alive)
  or normal rules. Not mid-swing (Held keeps the temp target).
- Sustained pressure: `_pressuredFor` (victim -> seconds under 2+ local
  attackers, decay 0.5x) in ManagedChargeTargeting; `_loneEnemies` (no
  other enemy within 3m) tagged for suggestions.
- Tactical states (GroupFight): TacticalState {Regroup, GroupAdvance,
  FrontlineReady, Engage, Support} mapped from the march phases; `[TACT]`
  transitions. Support = band + backline (behind team centroid along group
  forward). Facing policy: advance faces the group forward (`_nmFacingDir`
  used by the managed steer block), combat faces the target.
- Regroup: centroid of the ally cluster when separated (else nearest ally,
  else nearest enemy).
- Logs: `[SUGGEST]`, `[COMMIT]`, `[ARBIT]`, `[TEMP]`, `[TEMP-END]`,
  `[HELP]`, `[TACT]`; `[MCAG] why=` now carries the commitment tier.
- Spatial awareness (research/30 + spar clearance reused): `MarchAvoid`
  sidesteps around a wall ahead (`PickWallSide`, 45..180 deg clearance
  probe) instead of stopping; close-phase orbit goal checked with an
  unbounded straight-line fit probe (`AgentClearance.StraightReach` =
  `Agent.FindLongestDirectMoveToPosition` to the goal) -- blocked goal ->
  orbit rotated to the open side; `NmWallAway` (clearance ring + mission
  boundary away dir) pushes the standoff goal 0.6m off walls.
