# CombatAI

Overhauling Bannerlord's low-level infantry AI: aggressive instead of passive.
Vanilla melee AI spends most of its time blocking and circling — this mod gives
infantry real attack initiative (tempo and turn-taking so agents attack in
rhythm, riposte after blocks, press advantages) *and* a defensive brain that
scales with the situation:

- **1v1** — directional block/parry reads, dodges, and per-attack-type "fall
  for" chances so held attacks and feints genuinely bait defenders instead of
  everything being blocked.
- **2v1** — a defender layer: the outnumbered agent targets only the enemies
  attacking it, keeps them in view with a free camera, defends first, while
  coordinated attacker positioning keeps it from being surrounded.
- **Group fights / Charge** — a layered managed design: agents advance
  together in a loose line, hover at 1.5-2x reach and dart in to strike; the
  target system is an information service (graded suggestions) and every
  agent commits to a target by its own rules with centralized arbitration; a
  temporary quick switch reacts to a blocking target; defense is target-free
  (any enemy release is answered); spatial awareness keeps fighters off
  walls and rocks. See "Group fight design (managed Charge)" below.

.NET Framework 4.7.2 · Harmony 2 · MCM v5 · builds against the installed game's
TaleWorlds.* assemblies; output is a module DLL.

## How it works

- `CombatAiMissionBehavior` attaches a `CombatAiOverrideComponent` to every agent
  in supported modes (duel, spar, group fight, custom battle).
- The component intercepts native AI input callbacks (`OnAIInputSet`) and drives
  per-frame combat flags (attack / defend / move bits) from `ComputeDesiredFlag`.
- A duel FSM (Approach -> Windup -> Release -> Recover) picks attack kinds
  (quick, normal, held, feint) and decides when to swing, wait or reposition.
- A defense layer reads enemy swing directions/stages and issues mirrored
  blocks, parries and dodges, with per-opponent modeling.
- Group modes layer target selection, a defender FSM for 2v1s, coordinated
  target swaps and rigged movement on top of native locomotion.

## Group fight design (managed Charge)

The goal: agents push together as a group, meet the enemy line and fight as a
group - while the target system informs instead of forcing: every agent
commits to a target by its own rules, and a centralized arbitration pass only
resolves competing claims.

See `research/33_group_fight_player_guide.md` for the illustrated,
player-facing design. To make the PDF, pass that guide and the desired
output path to `tools/render_group_fight_design.py` (Python + ReportLab).
`32_group_fight_current_design.md` in `docs/` (mirror) or `research/`
(ExampleMod) retains the technical design and verification notes.

### Scope and modes

- **Managed scope** = arena group fight (CombatAI menu entry in the town
  arena; default 2v2, `combatai.groupsize N`) **or** any field/custom battle
  where the formation has a Charge order (`ManagedChargeTargeting.ManagedScope`).
- **Full bypass**: the managed target matrix (`_owned`) is the ONLY target
  authority. The native target slot never supplies a managed commitment; native
  auto-select keeps running (crash invariant: a melee target is never null)
  and managed code never writes it (`ManagedChargeTargeting.NativeWritesEnabled = false`).
  Diagnostic reads and identity-checked native strike probes are exceptions to
  ignoring that slot; they do not select targets.
- Defaults are ON so no console command is needed for the standard test:
  `combatai.chargetarget` (managed targeting), `combatai.nativemarch`
  (native-shaped movement), `combatai.suggest` (suggestion->commitment layer).
  Each has an `off` switch for A/B against the previous behaviour.

### Layers (top to bottom)

1. **Battlefield snapshot** (`ManagedChargeTargeting.PlanAndPublish`, 0.30 s
   cadence): live agent samples, per-team centroid/facing, per-fighter
   candidate list (distance, front, incoming, recent hit, projected/lead
   distance, path validity, crossing count vs fighting pairs, pressured ally,
   flank flag), fight pairs, local pressure and sustained pressure
   (`_pressuredFor`, decayed), lone enemies (`_loneEnemies`), and a shared
   local front. One inferred player focus feeds both incoming intent and
   allied coverage; the player is not assigned an AI target.
2. **Suggestion -> commitment** (`ManagedSuggestCommit.Commit`, per team):
   - Fixed rules: in-flight FSM/engine attack or pending write (`Held`),
     physical combat engagement, write hold, and melee contact. Mutual
     targeting alone is not a combat lock: engagement enters within
     `max(3.25 m, 2x reach)` and exits 1 m farther away; blocked targets
     cannot retain an engagement lock. Excess attackers may peel to a nearby
     free enemy while one fighter preserves coverage.
     Incoming threats, outside coverage and invalid frontage can override
     ordinary retention, but not an active swing.
   - **Temporary quick switch**: when the committed target holds a block
     (`Defend`/`DefendParry`) at engagement distance, a switch also requires
     an FSM-ready, in-view alternative within 1.1x strike reach that is not
     blocking. The 2.5 s window starts only after successful matrix
     publication (4 s cooldown after a hit, 6 s otherwise). It ends on
     window / hit / death, finishing any existing swing before returning.
     The primary stays reserved until the return is actually published.
   - **Ranked suggestion tiers**: present threat (nearby incoming or recent hit) >
     incoming on a comparable approach >
     help (candidate attacks an ally under 2+ local attackers for >= 5 s,
     within HelpMeters) > free / viable incumbent > piled or clearly
     inferior approach incumbent > best grade. Compare tier, incumbent
     preference, then grade explicitly; no additive score can cross tiers.
     Ordinary upgrades must persist for 0.9 s. A better approach must save
     at least 1.5 m, improve grade by 35%, and not worsen crossing/flank cost.
   - **Centralized arbitration** reserves published incumbents, outside
     claims (including the player's focus), and temporary primaries.
     Losers try the next
     suggestion. Joining a 1v1 is allowed when nothing is free; a target
     with 2+ committers produces explicit hold/support (`picks = -2`).
     An immediate incoming combat threat is the deliberate pile-cap exception.
3. **Matrix publication** (`CollectTeamPlan` -> `PublishCollectedPlans` ->
   `WritePublication`): the picks are written into `_owned`; only real changes
   are written (redundant republishes are skipped).
4. **Movement** (`NativeMarchGoal` in `CombatAiOverrideComponent.GroupFight.cs`):
   - Far (pd > 3x reach): advance cohesion - chase blended toward the group
     forward (local friendly centroid -> nearby enemy group; chase weight 0.35 far -> 0.85
     at the gate) + depth alignment and order-preserving lateral spreading.
     The 14 m width cap applies to the arena, not an entire field army.
     Arena scans use `ArenaRoster` only.
   - Close (pd <= 3x reach): close into reach, then hold the line.
     Repair meaningful depth or lateral drift when it preserves reach;
     make space under credible close pressure. No orbit rerolls or timed
     retreats. Contact does not revoke valid targets or reverse approach.
   - Separated fighters rejoin a local edge without dropping their target.
     Immediate threats, nearby relief and a validated incoming approach
     can take precedence. When repositioning, face nearby pressure.
   - No commitment: support about 1.6 m behind a nearby teammate rather than
     converging on the team centroid; rejoin when separated. With no allies,
     maintain defensive distance instead of chasing an uncommitted enemy.
   - Spatial awareness (`AgentClearance`, shared with spar): the existing
     wall and friendly-body sidesteps apply to advance, fighting and rejoin.
   - Facing: advance along the front and scan nearby threats. Close to the
     committed target, free look keeps it inside the attack-start cone.
     Windup through release steers directly at the published target;
     blocking can briefly turn toward a credible release without retargeting.
5. **Combat FSM**: new attacks require the live matrix target, including
   counters and ripostes, and are withheld during return-to-line movement.
   Unassigned fighters prefer an uncovered, path-valid local matchup at
   first contact. A close commitment takes precedence over regrouping,
   and an unrelated enemy holding a windup does not veto attack entry.
   Targetless agents run defense and finish existing
   actions, but the nearest-enemy fallback is not attack permission.
   The group wrapper owns the clock; the nested duel FSM does not advance it twice.
   In managed scope agents dodge only the player's
   kicks. Managed group feint block-taps are off. **Target-free defense**:
   intent alone is not a block trigger. A visible, in-reach release can
   be blocked without changing the defender's target; an incidental swing
   needs a stronger bearing toward the defender.

### Verification and remaining work

- `dotnet run --project tools/ManagedChargePlannerTest -- suggest` exercises
  the actual commitment implementation without game assemblies, including
  multi-pass churn, claim reservation, strict tiers, and temporary publication.
- Shared proximity groups and rejoin geometry are implemented, not yet
  seen in-game. Tactical states are still mostly descriptive; stable
  split/merge, coordinated tempo and route-aware gap selection remain open.
- Unit tests and compilation cannot establish in-game formation quality,
  facing/block success, or combat results. Recheck 2v2 and 20v20 in Bannerlord.
- Build `fc154341`: 42 regressions pass; Debug deploys with zero errors and
  four existing warnings. The `32` design document records the current
  contracts and runtime acceptance checklist.

### Console commands (group test)

- `combatai.chargetarget [on|off]` - managed Charge targeting (default on).
- `combatai.suggest [on|off]` - suggestion->commitment layer (default on;
  off = legacy planner `ManagedChargeTargetPlanner.Plan`).
- `combatai.nativemarch [on|off]` - native-shaped movement (default on;
  off = legacy beeline march).
- `combatai.groupsize N` - arena group fight team size (default 2v2).
- `combatai.mchargelog [off|decisions|full|snap]` - diagnostic verbosity
  (default full; budget 25k lines per fight, auto-reset per mission).
- `combatai.fixedtargetmanaged [on|off]` - fixed sticky 1v1 pairs test.
- `combatai.status` - current flags.

### Log lines to review

| Line | Meaning |
|---|---|
| `[MCHARGE] scope=... build=...` | managed scope start (build stamp = MVID) |
| `[MCPASS]` | one line per planner pass: counts, wantChange, wrote, planMs |
| `[MCAG]` | per-agent row: tgt, d, front, mutual, pile, atkrs, freeNear, opts (graded suggestions), depth, planned, wrote, `why=` (commitment tier), rejects |
| `[MCWHY]` / `[MCPUB]` | why a pick was made / publication details |
| `[MCCOVER]` / `[MCFRONT]` | inferred player claim changes / sampled local groups, contact and rejoin counts |
| `[MCHARGE] agent=#N matrix=#M` | a real target write |
| `[SUGGEST]` | ranked suggestion list + lone tags on a commitment change |
| `[COMMIT]` | proposed commitment and tier (threat/incoming/help/free/grade) |
| `[ARBIT]` | a claim shared, with tier |
| `[HOLD]` | all suggestions claimed by 2+ -> hold/support |
| `[TEMP]` / `[TEMP-END]` | temporary quick switch start / end + reason |
| `[HELP]` | help-tier commitment (pressured ally) |
| `[TACT]` | tactical state transitions |
| `[NMOVE]` | movement phase: adv/front/close/hold-line/align/make-space/rejoin/regroup, pd, align, speed |
| `[DUEL] ... side-attack blocked` | target-free side defense fired |
| `[DODGE]` | dodge execution |
| `[STUCK]` / `[RIGESC]` / `[RIGWALL]` | clearance / escape diagnostics |

### Files

- `ManagedChargeTargeting.cs` - managed scope, snapshot, validation,
  publication, matrix `_owned`, pressure/lone tracking, temp-state bridge.
- `ManagedChargeTargetPlanner.cs` - candidate grading + the legacy planner
  (`Plan`, joint/exchange machinery; used when `combatai.suggest off`).
- `ManagedSuggestCommit.cs` - the suggestion -> commitment layer: fixed
  rules, tiers, arbitration, temporary quick switch.
- `ManagedGroupTactics.cs` - inferred player focus, local groups, contact
  corridor and rejoin geometry.
- `CombatAiOverrideComponent.GroupFight.cs` - group FSM drive
  (`ComputeGroupPairFlag`), `NativeMarchGoal` (advance cohesion, holding/closing,
  spatial awareness), `NativeRegroupGoal`, tactical states, facing dir.
- `CombatAiOverrideComponent.GroupTarget.cs` - legacy group target/FSM
  interactions (defender layer etc.).
- `AgentClearance.cs`, `ClearanceMath.cs` - clearance ring, wall probe,
  `StraightReach`, boundary, stuck watch.
- `CombatAiMissionBehavior.cs` - flags/state (`ManagedChargeTargets`,
  `ManagedSuggestCommit`, `ManagedNativeMarch`, `GroupFightTeamSize`...).
- `CombatAiConsoleCommands.cs` - the `combatai.*` commands.
- Design docs: `docs/28_native_charge_movement_decoded.md` (native movement
  decode), `docs/29_group_combat_movement_layer.md` (movement layer),
  `docs/30_group_target_system_design.md` (suggestion->commitment design),
  `docs/31_group_commitment_review.md` (pre-ai143 review),
  `docs/32_group_fight_current_design.md` (current design and verification).

## File map

**Core FSM & combat brain**
- `CombatAiOverrideComponent.cs` — per-agent override: input interception, duel
  FSM, attack/release control, dodge execution, movement writes. The heart.
- `CombatAiOverrideComponent.Brain.cs` — initiative/tempo model, block-roll
  outcomes, held-vs-normal read, post-block follow-ups.
- `PlayerCombatModel.cs` — per-opponent modeling (habit reads; used for both
  player-facing and AI-vs-AI fights).
- `EngagementMap.cs`, `GroupEngagement.cs` — who-is-fighting-whom bookkeeping.
- `CombatAiTune.cs`, `CombatAiSettings.cs` — all tunables; aggressive group
  profile apply/restore; MCM settings.

**Dodges & spatial movement**
- `CombatAiOverrideComponent.AngleDodge.cs` — directional dodges
  (side/back/angle) and kick dodges.
- `AgentClearance.cs`, `ClearanceMath.cs`, `TacticalMovement.cs` — spatial ring
  model: nearby bodies, walls, blocked directions, learned avoidance.

**Group fight**
- `CombatAiOverrideComponent.GroupFight.cs` — movement orchestration:
  native-locomotion passthrough, intent translation while steering facing,
  rigged 2v1 (defender + both attackers), closing assist.
- `CombatAiOverrideComponent.GroupTarget.cs` — target scoring on top of
  native's pick, defender layer (2+ attackers), quick-switch surprise strikes,
  coordinated swaps, cover handoffs.
- `GroupTargeting.cs`, `GroupLineup.cs`, `GroupFormationAdvance.cs`,
  `CombatAiOverrideComponent.GroupLine.cs` — lineup and advance phases of
  staged group fights.

**Arena & spar**
- `ArenaDuoCoordinator.cs` — 2v1 drill partner coordination.
- `CombatAiOverrideComponent.SparRig.cs`, `SparRigPlanner.cs` — scripted spar
  duel (attacker slots around a defender).
- `ArenaCavalryPatch.cs`, `CombatAiOverrideComponent.Cav.cs` — mounted duels.
- `ArenaOverhaulBridge.cs`, `ArenaTeamPracticePatch.cs`, `ArenaShieldPatch.cs`,
  `CombatAiArenaBehavior.cs` — arena integration.

**Managed Charge targeting (group fight)**
- `ManagedChargeTargetPlanner.cs` — candidate grading + the legacy team-level
  planner: ranking, bilateral crossed-pair exchange, bounded 2v1 peel,
  close-front join veto (used when `combatai.suggest off`).
- `ManagedChargeTargeting.cs` — mission-thread snapshot, reach/path validation,
  target publication and scope ownership (the `_owned` matrix), sustained
  pressure / lone-enemy tracking. Enabled with `combatai.chargetarget`.
- `ManagedSuggestCommit.cs` — suggestion->commitment layer: fixed rules,
  ranked tiers (threat / incoming / help / free / incumbent / grade), arbitration,
  temporary quick switch, hold/support fallback.

**Native hooks & misc**
- `NativeSteerOverride.cs`, `NativeTargetGuard.cs`,
  `CombatAiOverrideComponent.CbTarget.cs` — custom-battle native target
  replica and a target-release guard.
- `NativeTargetScoring.cs`, `NativeTargetScoring.Spread.cs`,
  `NativeTargetTrace*.cs`, `NativeCacheAdmission.cs`, `JoinSwapPolicy.cs` —
  opt-in native targeting hook/tracing experiments kept for comparison; they
  are not the default targeting path.
- `CombatAiConsoleCommands.cs` — `combatai.*` console commands (mode toggles,
  group size, per-feature switches).
- `MasterStrikesBridge.cs`, `MasterStrikesCompat.cs`,
  `MasterStrikesHarmonyPatches.cs` — optional MasterStrikes integration.
- `CombatAiLog.cs`, `CombatAiMemoryBehavior.cs`, `FightScript.cs`,
  `CombatAiSubModule.cs`.

## Systems worth mining

- **Free camera / free attack** — the engine target lock stays on the current
  enemy while the agent's body facing is steered independently: side swings
  land without looking at the target, and a defender keeps multiple attackers
  in view at once. Native movement intent is captured in world space and
  re-expressed in the steered body frame so locomotion stays correct while
  facing elsewhere. Free-target/free-face modes drive locomotion and defense
  with no target lock at all. (`GroupTarget.cs` look computation, the
  translator in `GroupFight.cs`, facing writers in the main component.)
- **Dodge logic** — `AngleDodge` plus the dodge blocks in the main component:
  staged side/back steps triggered on the enemy's windup edge, mirrored to the
  swing direction, kick dodges for kicks.
- **Attack FSM** — Approach think-delay -> Windup with live side-checks ->
  feint redirect -> Release; tempo/quiet-time initiative so agents attack in
  rhythm instead of at random.
- **Defense reads** — ready-stage timing distinguishes held vs normal attacks;
  "fall for" mechanics let defenders misread held attacks sometimes.
- **Group layering** — native movement preserved through a locomotion window;
  layered systems activate only for their role (defender under 2+ attackers,
  quick-switch excursions, rigged 2v1).
- **Coordinated targeting** — swap pairs, cover handoffs, 2-attacker cap,
  "enemy targeting me" priority.

## Notes

- References resolve from the game install via the `BannerlordDir` property.
- Ships inside a host Bannerlord module; `SubModule.xml` and module metadata
  are not included here.
- Shared for design discussion.

## Credits

- **shortjake** — for the SJ debug build of `TaleWorlds.Native.dll` (named
  symbols + assert strings) that made the native-layer research possible, and
  for the NativeHook module whose hook recipe our managed native hooks
  (`NativeTargetGuard`, `NativeSteerOverride`) are based on.
- **EasyHook** — the `LocalHook` infrastructure used by the native hooks.
- **Arena Overhaul / ArenaOverhaulRedux** — the arena mod we integrate with
  (extended practice, duels, cavalry and team-practice support in
  `ArenaOverhaulBridge` and the arena patch files).
- **MasterStrikes** — optional soft-dependency: master-strike and clinch
  counters and animated dodge clips (`MasterStrikesBridge`, `Compat`,
  `HarmonyPatches`; reflection-only, silently off when absent).
- **Harmony**, **MCM** — patching and settings infrastructure.
