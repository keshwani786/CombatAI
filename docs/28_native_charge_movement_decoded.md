# 28 — Native charge movement, properly decoded (Retail 1.4.5 full bodies)

Question answered: how does native ACTUALLY move a foot melee fighter under a
Charge order, end to end? This supersedes the slot-system summary in research
24/25 where those docs conflict with the bodies below.

Provenance: full decompile pass Dec 12 — `C:/Tools/ghidra/move_decode.c`
(15 functions, bodies verified in Retail-1.4.5.gpr, program
`TaleWorlds.Native-use-this-or-you-are-dead.dll`). Constants resolved in
`C:/Tools/ghidra/dat_values.tsv` (109 DATs). RVAs are Retail 1.4.5.

## 0. THE SLOT MYTH — corrected (user doubt confirmed)

Earlier docs described "32 approach slots around the enemy, enemy+0x838
bitmask register, spiral-claimed". **No such machinery exists in the charge
movement path.** Verified across all 15 bodies:

- No reference to `enemy+0x838` or any per-victim slot bitmask ANYWHERE in the
  movement chain.
- `claim_approach_slot` (6c8900) is MISNAMED by the old decode: it is the
  **path→movement-order producer** — it converts the current goal into body
  commands (heading correction with hysteresis, gait flags, speed scaling).
  It runs EVERY update_main tick when locomotion-state==0, regardless of order
  mode. It does not claim positions around victims.
- `steer_submit_slot` (6c3e40) fires ONLY when the agent is NOT in combat
  chase (no valid target or not in combat state 7/8) AND aiComp+0x14d4 bit8 —
  a non-chase path (formation/order movement). In charge melee it never runs.
- The `get_slot_a/b/c` helpers inside steer_submit_chase read a per-agent
  STEERING STATE record (position/velocity/lead caches) — not positions on a
  victim ring.

## 1. The per-tick chain in charge (foot melee), verified bodies

```
update_main (6b7190), on decision tick:
  classify_move_demand(+0x26f)
  compute_desired_velocity(+0x26f, ...)   <- direction-of-demand brain (70f5e0)
  compute_avoidance(pathObj+0x30)         <- proximity-map solver (6cb760)
  if locomotion-state(agent+0x5f0) == 0:
      claim_approach_slot(pathObj, orderChannel+0x1578)   <- movement-ORDER producer
      nav_path_side_decide(pathObj, ...)                  <- corridor side pick
  combat gates -> attack_behavior_dispatch OR state 5
  facing_quat_apply(orderChannel, desiredDir)             <- rate-limited facing

dispatch_simple_behavior (6aaf20), per tick:
  switch (aiComp+0x14f8 order-mode):
    mode 0 -> resolve_move_order_frame    (the charge/auto frame)
    mode 1 -> engage_commit_timer         (courage accumulator)
    ...
  then THE KEY GATE:
    chase = explicit goal (+0x1304) valid
            OR (no mount AND target valid (+0x1504/+0x225c) AND combat state 7/8)
    if chase:            steer_submit_chase(pathObj, frame)   <- COMBAT STEERING
    elif bit8 && mode!=8: steer_submit_slot(pathObj, frame)   <- never in charge
```

So in charge melee the movement goal ALWAYS passes through
`steer_submit_chase`. That function IS the charge movement brain.

## 2. steer_submit_chase (6c46a0, ~900 lines) — the combat steering

Inputs: target = explicit goal +0x1184 else committed/pending bank.
Output: rewrites the movement frame's goal position.

### 2a. FAR phase — direct chase
Close-gate: `(targetDyn+0x8c)^2 * 100` vs distance^2 — i.e. beyond
~10x(target+0x8c) the goal is just the target's nav context = walk straight
at the target. (+0x8c exact meaning unresolved — likely a speed or radius
scale; the gate evaluates to a few meters either way.)

### 2b. CLOSE phase — THE STANDOFF-ORBIT GOAL (the core discovery)
Within the gate, the goal is NOT the target's position:

```
leadPos   = victimPos + victimVel * lead       (velocity-corrected)
goal      = leadPos - orbitDir * standoff
```

- **orbitDir** — a PERSISTENT per-agent unit-ish vector stored at
  pathObj+0x11e0. Re-rotated on a timer (timebase DAT_180d9d9c0 array,
  per-agent jitter scaled by agent+0x35c * 100000 ticks) by a xorshift-random
  angle in **±45°** (uVar21 * 3.6573e-10 - 0.785398, verified constants).
  The rotation applies to the existing vector — a slow random walk around
  the victim. THIS is native's micro-positioning: fighters never stand
  statue-still in melee; they keep drifting around their victim.
- Selection of the orbit vector when victim is NOT crowded (victim+0x828
  attacker count < 2) and self on foot: the random persistent vector.
  When victim IS crowded (>= 2 attackers) and aiComp+0x17a0 valid: a
  direction derived from the victim's facing/attack dir (sign-flipped) —
  i.e. latecomers position off the victim's front/back axis differently.
- **standoff distance** — base scaled from steering constants and self speed,
  then shaped:
  * victim mid-attack (victim+0x21c == 3, or ==7 in specific sub-state):
    standoff INCREASES by victim capsule/weapon terms — you back off a
    swing in progress.
  * victim crowded (>= 2 attackers): standoff DECREASES by aiComp+0x17a8 —
    you press in closer when the victim is distracted by others.
  * AI victims use victim+0x9b0 in a range comparison; there is a hard floor
    so you never hug inside the minimum.
- **overshoot correction**: when self nearly stationary and the straight
  push would overshoot, the goal pulls along current velocity (avoids
  orbit-spiraling at contact).

### 2c. Ally-passing — sampled sidesteps, not boids
The proximity-map query (mission+0x1184378 grid) scans neighbors in the
SAME group (rec+0x4fc == aiComp+0x15a4) in states 2/8. For each: generate a
randomized sidestep candidate near the neighbor, fit-probe it
(find_longest_direct_move), score by (progress-toward-goal * clearance^2),
keep the best. A few samples per recalc — cheap and noisy, not continuous
steering. (matches research 11 §3)

### 2d. Mode-2 defense demand
If order-mode==2 and a valid demand exists and target is in a DIFFERENT nav
group: goal = own position with mode-3 direct — hold, don't path into the
unreachable.

## 3. compute_desired_velocity (70f5e0, ~1200 lines) — demand DIRECTION

Despite the name it produces a DIRECTION (unit-ish vec), not a speed.
Priority chain for foot melee in charge:

1. Explicit override channels (vehicle/+0x2218 demand, mount bone matrices).
2. Chase active (+0x19c==1) with valid target: **straight at the target's
   (or its mount's) position** — normalized.
3. Formation frame enabled: the frame direction.
4. steer demand vector from the path object (+0x180 context) — the
   avoidance/goal-adjusted direction.
5. `random_dir_vec2` LAST-DITCH fallback — when nothing is valid the agent
   still gets a random direction (never a zero demand!). Noise-as-policy is
   a native design pattern, present in both movement and the orbit vector.

## 4. claim_approach_slot (6c8900) — the movement-ORDER producer

Converts goal/path into body commands on the +0x1578 channel:

- **Gait**: dist-to-goal / max-speed compared against time thresholds
  (0.4/0.8/1.5/2.5s constants by context) — RUN when far, WALK when close;
  arrival anticipation, not fixed distances. Flags written: 0x4000/0x2000
  base | (0x800/0x1000) gait bits at channel+0x28.
- **Approach-angle hysteresis** (+0x476 latch): angular error to goal beyond
  ~±0.3-1.5 rad latches a correction sign with clamped magnitude, unlatches
  inside a tighter band — arc-approach correction without chatter.
- Mount/vehicle branches (0x800 riding) — separate override, not relevant to
  foot melee.
- Speed scales DOWN with heading error — the doc-21 turn-budget rule:
  forward demand is cut when misaligned so turning authority exists.

## 5. compute_avoidance (6cb760) — the proximity solver

Runs on the path object BEFORE order production. Keys on the proximity map;
nudges the move target laterally around blocking bodies; uses the fit-probe.
Interacts with nav_detour_cost and goal-distance^2 comparisons scaled by
+0xb8 (arrival radius?) — near arrival it disengages so the agent doesn't
orbit-jitter at the destination. Detail arithmetic not fully lifted — treat
as "local lateral correction, disabled near arrival".

## 6. What this means for the managed replica (implemented after this doc)

ge movement shape, compressing everything verified above:

```
per fighter per tick:
  target = matrix target; if none: hold
  dist = distance to target
  FAR (dist > CloseGate ~ 3x reach):
      aim = victimPos + victimVel * leadT     (intercept lead)
      dir = normalize(aim - myPos); mag = 1
  CLOSE (dist <= CloseGate):
      orbitDir: persistent per-agent unit vector, init = bearing victim<-me,
                re-rotated random +/-45 deg every ~1.2-2.2s (per-agent jitter)
      standoff = reach * 0.85
                 + reach * 0.5 if victim mid-attack (Ready/Release/QuickReady)
                 * 0.8 if victim crowded (other attackers present)
                 floor 0.55 * reach
      standPos = victimPos + victimVel * leadC - orbitDir * standoff
      vec = standPos - myPos
      arrival latch: inside 0.3m -> zero input, re-arm at 0.45m
      dir = normalize(vec); mag taper 0.6 within 1.6x reach
  shared post: wall-probe veto + friendly-body sidestep (existing
               PairMarchGoal avoidance pipeline)
```

Deliberately NOT replicated in v1: nav corridor side-decide (arena is open
ground), the fit-probe sidestep sampling (our clearance ring is a superset),
the mount paths, scripted frames. The async navmesh pathing stays native-free
- the arena pit is small and walkable straight.

The anti-statue property comes free: even when the victim stands still, the
orbit re-roll keeps the stand position drifting, so the agent micro-adjusts
continuously. The victim-attacking widening synergizes with defense: backing
a half-step out of a swing is native behavior, not cowardice - the FSM block/
dodge layer is unaffected (it reads attack stages, not movement).
