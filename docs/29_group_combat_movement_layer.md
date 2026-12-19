# 29 — Group-combat movement layer (advance cohesion + line band/dart)

Current implementation note: this document records the original movement
design, not a complete description of the current build. Read
`31_group_commitment_review.md` for the response4 corrections: ordinary
target changes stage first, accepted temporary attacks dart immediately,
weak local cohesion continues in the staging band, and targetless agents
support behind a teammate. Tactical states remain descriptive.

User spec (verbatim, Dec 15): agents advance together, roughly in line; when
the lines meet both sides hover at 1.5–2× combat range and move back and forth
so they can quickly come in range and attack; teammates who are separated
rejoin the group when not fighting; position is a loose preference (no fixed
slots); agents must not get between teammates' sight/attack lines or into a
fighting pair. A suggestion-based target system is the NEXT layer (not in
this build) — the target authority stays the managed planner for now.

A ChatGPT design doc (group_fight_design.pdf / read.txt) proposed a full
"formation-aware, decentralized" architecture (group awareness, tactical
brain, commitment registry, voluntary commitments + arbitration, 20 sections).
We take the DESIGN IDEAS only, with a grain of salt (it has limited project
context) — the smallest useful subset is implemented here, inside the
existing managed movement brain (`NativeMarchGoal`), reusing the research-28
native decode:

- FAR phase (pd > 3× reach): the research-28 straight chase is blended with
  the group forward (friendly centroid → enemy centroid) — chase weight
  NmChaseFar (0.35) far away, rising to 1.0 at the close gate — plus a
  bounded cohesion term: depth alignment (a leader slows to 0.65× when
  >0.75 m ahead of local neighbours; a trailer keeps full speed; never pulled
  backward) and a lateral spacing push (1.6 m radius, gain 0.55). Dead zones
  keep corrections quiet. Position is a preference, never a constraint.
- CLOSE phase (pd ≤ 3× reach): the same standoff-orbit goal (research 28)
  now runs a band/dart cycle:
  - BAND: hold 1.75× reach (1.5–2× band) on the orbit ring; widen 0.25×
    when the victim is mid-swing.
  - DART: on a jittered rhythm (0.8–2.0 s wait, 2.2 s max dart) — or
    immediately if the FSM is mid-swing — close to the decoded strike
    standoff (0.85× reach, +0.5 when victim swings, ×0.8 when crowded,
    floor 0.55×), fight, then back out to the band once the FSM returns to
    Approach. The orbit re-roll (±45°/1.6 s) continues in both phases so
    the line is never statue-still.
- REGROUP: no live target → move to the nearest ally (else nearest enemy)
  instead of standing still (`NativeRegroupGoal`).
- Arena scope: neighbour/centroid scans use `ArenaRoster` only (the arena
  master/spectators are human too and must not pull the line).

Diagnostics: `[NMOVE] Agent #N: phase=adv|band|dart|regroup dart=0|1 pd=
align= standoff= speed=` (0.75 s per agent, 1200 global cap). The existing
[MCAG] rows keep logging spd.

Not in this build (later steps from the design): suggestion-based target
service + per-agent commitment with arbitration; primary vs temporary combat
target; side-threat facing policy; sustained-pressure assist; backline /
frontage states.

Watch in the next test: advance should look like a loose line pushing
together (leaders slow, no scatter-chasing); at contact both lines should
hover around 1.75× reach and dart in/out (phase=band ↔ phase=dart in
[NMOVE]); fighters should never freeze in the band (orbit re-roll keeps
motion); regroup should fire when a fighter loses its target.
