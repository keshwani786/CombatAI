# ai168: Quick Switches And Frontline Priorities

Review scope: `BCCrBridge_combat_ai168.txt`, 57,767 lines, build `ed2732de`.
The file contains two arena rounds with three managed AI plus the player.
The `GroupFight5v5` menu name does not make these ten-fighter tests:
the menu records `opponents=3`, and planner passes report three scoped AI.
There is no field-battle evidence in this file.

Source publication:
- Working repository attack commit: `b3f6ff0`.
- GitHub verified checkpoint: `329f340`, corresponding to local `51a6102`.
- GitHub attack-regulation commit: `ca9fed7`.
- GitHub checkout: `CombatAI-github`, not the mixed ExampleMod history.
- No gameplay changes are made by this review.

## Measured Results

Counts come from matching each `[TEMP]` to its actor's next `[TEMP-END]`
within that round, cross-checked against `[TEMP-STATS]`. All 104 starts
have matching endings; counters reset between rounds.

| Result | Round 1 | Round 2 | Total |
| --- | ---: | ---: | ---: |
| Published temporary switches | 30 | 74 | 104 |
| Recorded temporary melee hits | 5 | 12 | 17 |
| Ended `swung`, without a recorded temporary hit | 6 | 28 | 34 |
| Ended `threat-or-frontage` | 17 | 29 | 46 |
| Ended `expired` | 2 | 5 | 7 |

The recorded hit fraction is 17/104, about 16.3%. This is not an overall
combat hit rate. `swung` means the temporary quick-start state aged enough
to finish its visit; it is not engine proof of a released, missed, blocked
or parried strike. Hit accounting only receives non-missile `StrikeAgent`
collisions, via `CombatAiMissionBehavior.OnAgentHit`.

Twenty-two of the 46 `threat-or-frontage` endings occur 0.3 seconds after
publication (at most 0.4 seconds), roughly one planner pass later. These
are demonstrably short-lived visits, not 22 proven unnecessary aborts.

Eighty switches leave the player for the other enemy AI; thirteen switch
toward the player; eleven are other AI-to-AI combinations. Of the thirteen
toward-player visits, two record hits, six end `swung`, four end
`threat-or-frontage`, and one expires. Player IDs are #168 and #224.

The approved permanent covered-opponent handoff is separate:
162 sampled `[MCAG]` rows use `commit:uncovered`, versus 104 temporary
visits. Do not add these sampled rows to the temporary attempt counter.

## What Actually Restricts Quick Switching

1. **A usable opening, not simply a shield.**
   `ManagedSuggestCommit.QuickTarget` requires a valid retained primary,
   no peel condition, and either a covered/blocking primary or an exposed
   alternate. The alternate must be attackable from the current position,
   not a blocker covering this fighter, not externally claimed, and below
   the two-managed-claim pile limit. Holding a shield at one fighter
   encourages that fighter to look away; it does not guarantee the player
   is open to another fighter. `ManagedGroupTactics.Opening` evaluates the
   direction the candidate actually covers.

2. **No loaded-attack sacrifice to buy a switch.**
   `CanTakeTemporaryAttack` requires the attack FSM to be in Approach,
   with no physical ready/release, committed defense, dodge, watch pause,
   return-to-line state, or dangerous-release veto. A loaded fighter can
   record a switch offer, but must keep the existing chain. In the sampled
   event-biased MCAG rows, 5,199/8,974 have `held=attack-stage`. This is not
   a time fraction or a count of rejected eligible openings.

3. **Immediate range and line safety.**
   `CanAimTemporaryAttack` requires distance <= 1.15 personal reach,
   view dot >= 0.3, direct-target exposure <= 0.24, and the existing
   target/pressure view test. The planner also checks pursuit, line fit
   outside weapon reach, claims, and a 2.5-second cooldown after a hit
   or normally 3.75 seconds after other endings. The rejected step-in
   experiment is absent.

4. **Short-lived temporary commitments.**
   The active temporary state ends when the actor is not held and
   `keepAllowed` becomes false. This single `threat-or-frontage` label
   combines local danger, a different incoming opponent, coverage,
   relief and pursuit changes. `keepAllowed` is recomputed using the
   currently published target, which is now the temporary opponent.
   Audit this against the saved primary and actual mandatory danger;
   do not assume every such end is either a bug or a necessary defense.

5. **Admission and release no longer ask the same safety question.**
   The new attack FSM can preserve its watch for a matching lateral
   release, but temporary admission still calls the older direct-target
   `CanAimTemporaryAttack`. Conversely, admission does not check the new
   supported weapon line and ally sweep policy before publishing.
   There are four capped attack-policy `defer` records for an active
   temporary opponent, across three visits. This proves policy deferral
   can occur during a visit; it does not identify the reason for all 46
   frontage/threat endings or measure how many lateral openings were
   rejected before publication.

The legacy `[GSW]` is a generic distance/native-strike-probe gate, not a
temporary-switch rejection log. Its 513 `closed` and 22 `OPEN` records
must not be used to rank quick-switch vetoes. Likewise the old FSM
switch-demand path is intentionally disabled; the live path is the
suggestion/commitment temporary state, not that legacy demand counter.

## Concrete Log Evidence

- Lines 86 and 22,635 identify `ed2732de` for the two arena missions.
- Lines 3,674-3,682 show a published switch #170: #168 -> #171, and the
  matching actor/candidate geometry. This is a real matrix publication,
  not just an offered switch.
- Lines 4,878-4,900 show the next #170 visit ending after 0.304 seconds.
  At publication the alternate is about 1.2 m away. By the next pass it is
  about 1.9 m away, while the primary is about 1.4 m away and marked
  incoming. Both relative movement and renewed danger matter; the log
  does not establish which movement rule caused this.
- Lines 8,636-8,700 include two attack-policy deferrals inside one visit
  followed by a generic temporary end.
- Lines 2,107 and 2,136 show free-lateral release inputs. Across the two
  capped policy samples there are 72 free-lateral and 646 direct release
  inputs, 170 deferrals and 72 redirect decisions. Inputs are not proof of
  a hit or visible feint; caps prevent whole-fight rate comparisons.
- There are 87 STUCK records, but this is not evidence that all movement
  stalls come from terrain. Some report a clear ring and no blocking
  entity; combat ownership and actual displacement must be distinguished.

## Recommended Next Work

1. **Instrument the funnel before loosening it.** Add per-candidate reason
   totals for primary eligibility, held state, cooldown, exposure, claims,
   pursuit, line fit, reach, view, defense, and safe weapon line. Split
   temporary endings into genuine incoming danger, primary coverage,
   line separation, pursuit failure and opportunity loss. Correlate one
   visit ID through offer, publication, quick-start input, observed engine
   release, collision and return. Keep logs bounded, but preserve totals
   after detail caps. This instrumentation is proposed, not implemented.

2. **Share a read-only safe-attack query.** Have temporary admission and
   attack release use the same supported direction/ally-lane/watch policy.
   Permit a lateral opportunity only when it is already reachable and
   safe from the existing watch. Retain real defense, claim and line
   protections; do not expand reach or resurrect step-in movement.

3. **Audit opening lifetime before increasing frequency.** A safe opening
   should plausibly last through the quick windup, not merely pass a
   single position sample. Check relative velocity and actual safe
   release time. Audit the 0.5-second `swung` bookkeeping threshold,
   which is measured from publication, not observed engine release.
   Preserve attack ownership and immediate real-danger interruptions;
   do not add a minimum visit that suppresses defense or force a swing.

4. **Optimize useful fighting contact, not line straightness.** In a
   separate future movement experiment, compare a proposed shoulder/
   line correction against holding a currently fightable position.
   Prefer a correction that preserves safe striking reach and support.
   Only fighters actually threatened by a rear/flank arrival should peel;
   do not make the whole front chase the player or repeatedly retreat.

5. **Validate at field scale.** Repeat controlled 2v2/2v1, 8v8 scatter,
   uneven 6v3, and wall/shove/rear-pass cases against the known-good
   frontline. Measure safe time in reach, loading-to-release latency,
   switch survival, confirmed contact, exposure, ally distance and
   repeated retreat. Do not tune a field frontline from two arena rounds
   or trust simulator weapon-contact results it does not model.

The first proposed implementation is observability plus a shared attack
feasibility query. Movement changes are a separate controlled experiment,
not part of this review or the published attack-regulation build.
