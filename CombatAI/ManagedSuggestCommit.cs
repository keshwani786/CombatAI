using System;
using System.Collections.Generic;
using static CombatAI.ManagedChargeTargetPlanner;

namespace CombatAI
{
    // =====================================================================
    // research/30 -- suggestion -> commitment target layer.
    //
    // The planner's graded candidate list (Fighter.Options) IS the suggestion
    // list (front + flank candidates, ~3 relevant). Each fighter commits by
    // itself through the reused rules, then a centralized arbitration pass
    // resolves duplicate claims on the same enemy (better score wins; the
    // loser takes its next suggestion). The temporary quick switch (target
    // holds a block -> brief switch ~2.5s -> return to the primary) lives
    // here as a per-agent state machine.
    //
    // Rule tiers per free fighter (research/30 §2):
    //   engaged  -- physical combat, with enter/exit hysteresis (fixed)
    //   held     -- attack stage / pending write (fixed)
    //   hold     -- recent write hold (fixed)
    //   sticky   -- melee contact (fixed unless exposed)
    //   help     -- candidate attacks an ally under 2+ local attackers for
    //               >= 5s and is within HelpMeters (priority 3)
    //   free     -- candidate not claimed by any teammate, near (priority 2)
    //   grade    -- best graded suggestion, formation-penalised flank (0/1)
    // =====================================================================
    internal static class ManagedSuggestCommit
    {
        private const float TempWindowSeconds = 2.5f;    // research/30 §3 window
        private const float TempCooldownSeconds = 4f;    // between temp switches
        private const float TempCandidateMeters = 4f;    // nearby suggestion only
        private const float TempTriggerRange = 5f;       // target must be this close to be "blocking at me"
        private const float HelpSeconds = 5f;            // sustained-pressure threshold
        private const float FlankFormationPenalty = 0.8f;
        private const float LoneBonus = 0.15f;
        private const float SwitchConfirmSeconds = 0.9f;
        private const int MaxLogs = 900;

        internal sealed class CombatContext
        {
            public Func<int, bool> IsLive, HoldsBlock;
            public Func<int, bool> AtFrontContact { get; set; }
            public Func<int, int, bool> CanAttack;
            public Func<int, int, bool> CanPursue { get; set; }
            public Action<string> Log;
        }

        private struct TempState
        {
            public int TempTarget, Primary;
            public float Until, Started;
            public bool Returning;
            public string EndReason;
        }
        private static readonly Dictionary<int, TempState> _temp = new Dictionary<int, TempState>();
        private static readonly Dictionary<int, float> _tempCooldown = new Dictionary<int, float>();
        private static readonly Dictionary<int, int> _engaged = new Dictionary<int, int>();
        private static readonly Dictionary<int, (int Target, float Since)> _switchIntent =
            new Dictionary<int, (int, float)>();
        private static Action<string> _logger;
        private static int _logCount;

        internal static void Reset()
        {
            _temp.Clear();
            _tempCooldown.Clear();
            _engaged.Clear();
            _switchIntent.Clear();
            _logger = null;
            _logCount = 0;
        }

        private static void Log(string line)
        {
            if (_logCount >= MaxLogs) return;
            _logCount++;
            _logger?.Invoke(line);
        }

        internal static void Forget(int id)
        {
            _temp.Remove(id);
            _tempCooldown.Remove(id);
            _engaged.Remove(id);
            _switchIntent.Remove(id);
        }

        internal static bool IsTemporaryTarget(int actor, int target)
            => _temp.TryGetValue(actor, out TempState state) && !state.Returning
                && state.Started >= 0f && state.TempTarget == target;

        // A proposal is not a combat commitment until the matrix accepts it.
        internal static void ConfirmPublished(int actor, int actual, float now)
        {
            if (!_temp.TryGetValue(actor, out TempState state)) return;
            if (state.Returning)
            {
                if (actual != state.Primary) return;
                _temp.Remove(actor);
                _tempCooldown[actor] = now + (state.EndReason == "hit" ? TempCooldownSeconds : TempCooldownSeconds * 1.5f);
                Log($"[TEMP-END] #{actor} -> #{actual} reason={state.EndReason}");
            }
            else if (state.Started < 0f)
            {
                if (actual != state.TempTarget)
                {
                    _temp.Remove(actor);
                    _tempCooldown[actor] = now + 1f;
                    Log($"[TEMP-CANCEL] #{actor} temp=#{state.TempTarget} reason=not-published");
                    return;
                }
                state.Started = now;
                state.Until = now + TempWindowSeconds;
                _temp[actor] = state;
                Log($"[TEMP] #{actor} primary=#{state.Primary} temp=#{actual} reason=attack-opportunity until={TempWindowSeconds:F1}s");
            }
        }

        private static float EngagementEnter(Fighter f) => Math.Max(MeleeStickMeters, f.Reach * 2f);

        private static bool CombatEngaged(Fighter f, Candidate[] options)
        {
            bool wasEngaged = _engaged.TryGetValue(f.Id, out int previous) && previous == f.Current;
            bool engaged = f.Current >= 0 && !f.CurrentBlocked && TryOption(options, f.Current, out Candidate current)
                && current.Distance <= EngagementEnter(f) + (wasEngaged ? 1f : 0f)
                && (wasEngaged || f.CurrentIncoming || current.Incoming || current.RecentHit || f.CurrentInMeleeFront);
            if (engaged) _engaged[f.Id] = f.Current;
            else _engaged.Remove(f.Id);
            return engaged;
        }

        private static bool IncomingThreat(Fighter f, Candidate c)
            => (c.Incoming || c.RecentHit) && c.Distance <= EngagementEnter(f)
                + (_engaged.TryGetValue(f.Id, out int id) && id == c.Id ? 1f : 0f);

        internal static bool IsCloseRelief(Candidate c)
            => c.PressuredAlly >= 0 && c.Distance <= 8f && c.PathDistance <= 10f;

        internal static float IncomingApproachRange(IEnumerable<Candidate> options, Dictionary<int, int> externalClaims)
        {
            float nearest = float.MaxValue;
            foreach (Candidate c in options)
                if (externalClaims == null || Claims(externalClaims, c.Id) == 0)
                    nearest = Math.Min(nearest, c.Distance);
            return Math.Max(8f, nearest * 1.35f + 2f);
        }

        internal static int[] Commit(Fighter[] fighters, Dictionary<int, int> externalClaims,
            Dictionary<int, float> pressuredFor, HashSet<int> loneEnemies, float now,
            CombatContext combat, Func<int, int, float, bool> struckSince)
        {
            _logger = combat?.Log;
            int n = fighters.Length;
            int[] picks = new int[n];
            Candidate[][] options = new Candidate[n][];
            var reservedPrimary = new int[n];
            for (int i = 0; i < n; i++)
            {
                options[i] = SortedCopy(fighters[i].Options);
                reservedPrimary[i] = -1;
            }

            // Teammate claims from the CURRENT matrix state: who is already
            // committed to whom -- the "free enemy" rule reads this.
            var currentClaims = new Dictionary<int, int>(externalClaims);
            for (int i = 0; i < n; i++)
            {
                AddClaim(currentClaims, fighters[i].Current, +1);
                // research/30 (GPT review F): a temp switch publishes the temp
                // target in the matrix, but the PRIMARY commitment must stay
                // claimed -- teammates must not see it as a free enemy while
                // its attacker reacts to someone else.
                if (_temp.TryGetValue(fighters[i].Id, out TempState ts0)
                    && ts0.Primary >= 0 && ts0.Primary != fighters[i].Current)
                {
                    AddClaim(currentClaims, ts0.Primary, +1);
                    reservedPrimary[i] = ts0.Primary;
                }
            }

            var fixedPick = new bool[n];
            var rankedIds = new List<int>[n];
            var rankedScore = new List<float>[n];
            var rankedPri = new List<int>[n];
            var whyOf = new string[n];
            var engaged = new bool[n];
            var strikingMatchup = new bool[n];
            var localOpening = new bool[n];
            var keepAllowed = new bool[n];
            var peeling = new bool[n];
            var keeper = new Dictionary<int, int>();
            for (int i = 0; i < n; i++)
            {
                engaged[i] = CombatEngaged(fighters[i], options[i]);
                Fighter f = fighters[i];
                if (combat?.AtFrontContact?.Invoke(f.Id) == true)
                {
                    strikingMatchup[i] = !f.CurrentBlocked && TryOption(options[i], f.Current, out Candidate strike)
                        && strike.Distance <= f.Reach && strike.Front >= 0.5f;
                    localOpening[i] = f.Current < 0 && Array.Exists(options[i], c => IsFrontMatchup(f, c)
                        && Claims(currentClaims, c.Id) == 0 && combat.CanPursue?.Invoke(f.Id, c.Id) != false);
                }
                if (f.Current < 0 || f.CurrentBlocked || !TryOption(options[i], f.Current, out Candidate cur)) continue;
                if (!keeper.TryGetValue(f.Current, out int old)
                    || (engaged[i] && f.CurrentIncoming && !(engaged[old] && fighters[old].CurrentIncoming))
                    || ((engaged[i] && f.CurrentIncoming) == (engaged[old] && fighters[old].CurrentIncoming)
                        && (cur.Distance < DistanceTo(options[old], f.Current)
                            || (cur.Distance == DistanceTo(options[old], f.Current) && f.Id < fighters[old].Id))))
                    keeper[f.Current] = i;
            }

            for (int i = 0; i < n; i++)
            {
                picks[i] = -1;
                Fighter f = fighters[i];
                bool currentThreat = !f.CurrentBlocked && TryOption(options[i], f.Current, out Candidate currentOption)
                    && IncomingThreat(f, currentOption);
                bool answerIncoming = !currentThreat && Array.Exists(options[i],
                    c => c.Id != f.Current && IncomingThreat(f, c) && (!strikingMatchup[i] || c.RecentHit));
                bool coveredByAlly = f.Current >= 0 && Claims(externalClaims, f.Current) > 0 && !currentThreat;
                bool canKeep = f.Current >= 0 && combat?.CanPursue?.Invoke(f.Id, f.Current) != false;
                bool canRelieve = !engaged[i] && !strikingMatchup[i] && !currentThreat && Array.Exists(options[i], c => c.Id != f.Current
                    && IsCloseRelief(c) && Claims(currentClaims, c.Id) == 0 && combat?.CanPursue?.Invoke(f.Id, c.Id) != false);
                keepAllowed[i] = !answerIncoming && !coveredByAlly && !canRelieve && (canKeep || currentThreat);
                peeling[i] = coveredByAlly || (keeper.TryGetValue(f.Current, out int keeperIndex) && keeperIndex != i
                    && Claims(currentClaims, f.Current) >= 2
                    && Array.Exists(options[i], c => c.Id != f.Current && Claims(currentClaims, c.Id) == 0
                        && !c.Flank && EffectiveDistance(c) <= Math.Max(4f, f.Reach * 3f)));

                // A joint/excursion pick (legacy machinery) stays fixed.
                if (f.JointPick >= 0)
                {
                    picks[i] = f.JointPick;
                    fixedPick[i] = true;
                    whyOf[i] = f.Why ?? "joint:unspecified";
                    continue;
                }

                if (!f.Held && _temp.ContainsKey(f.Id) && !keepAllowed[i])
                {
                    _temp.Remove(f.Id);
                    _tempCooldown[f.Id] = now + TempCooldownSeconds * 1.5f;
                    Log($"[TEMP-END] #{f.Id} reason=threat-or-frontage -> normal rules");
                }
                // --- temporary quick switch state (research/30 §3) ---
                if (_temp.TryGetValue(f.Id, out TempState ts))
                {
                    if (f.Held)
                    {
                        // mid-swing: hold what the body is doing, keep the window
                        picks[i] = f.Current;
                        fixedPick[i] = true;
                        whyOf[i] = $"temp:held(#{f.Current})";
                        continue;
                    }
                    bool expired = ts.Started >= 0f && now >= ts.Until;
                    bool hit = ts.Started >= 0f && struckSince != null && struckSince(f.Id, ts.TempTarget, ts.Started);
                    bool tempAlive = combat?.IsLive?.Invoke(ts.TempTarget) == true;
                    if (ts.Returning || expired || hit || !tempAlive)
                    {
                        string reason = ts.Returning ? ts.EndReason : hit ? "hit" : expired ? "expired" : "invalid";
                        int primary = ts.Primary;
                        if (primary >= 0 && primary != ts.TempTarget && combat?.IsLive?.Invoke(primary) == true
                            && TryOption(options[i], primary, out Candidate primaryOption)
                            && combat?.CanPursue?.Invoke(f.Id, primary) != false
                            && (Claims(externalClaims, primary) == 0 || IncomingThreat(f, primaryOption)))
                        {
                            ts.Returning = true;
                            ts.EndReason = reason;
                            _temp[f.Id] = ts;
                            picks[i] = primary;
                            fixedPick[i] = true;
                            whyOf[i] = $"temp-end:return-primary(#{primary},{reason})";
                            continue;
                        }
                        _temp.Remove(f.Id);
                        _tempCooldown[f.Id] = now + TempCooldownSeconds * 1.5f;
                        Log($"[TEMP-END] #{f.Id} primary=#{primary} reason={reason} -> normal rules");
                        // fall through to the normal commitment rules
                    }
                    else
                    {
                        picks[i] = ts.TempTarget;
                        fixedPick[i] = true;
                        whyOf[i] = $"temp:switch(#{ts.TempTarget})";
                        continue;
                    }
                }

                // --- fixed rules: no change ---
                if (f.Held)
                {
                    picks[i] = f.Current;
                    fixedPick[i] = true;
                    whyOf[i] = $"held:{f.HeldReason ?? "unknown"}";
                    continue;
                }
                // --- temporary quick switch trigger (research/30 §3):
                //     the committed target holds a block -> brief switch to a
                //     nearby suggestion (prefer a free one), then return. ---
                if (keepAllowed[i] && !peeling[i] && f.Current >= 0 && !f.CurrentBlocked && combat != null
                    && TryOption(options[i], f.Current, out Candidate curC)
                    && EffectiveDistance(curC) <= Math.Min(TempTriggerRange, EngagementEnter(f))
                    && combat.HoldsBlock?.Invoke(f.Current) == true)
                {
                    _tempCooldown.TryGetValue(f.Id, out float cd);
                    if (now >= cd)
                    {
                        int best = -1;
                        float bestScore = float.MinValue;
                        foreach (Candidate c in options[i])
                        {
                            if (c.Id == f.Current) continue;
                            if (combat.CanPursue?.Invoke(f.Id, c.Id) == false) continue;
                            if (c.Distance > TempCandidateMeters) continue;
                            if (f.BackLine && c.Flank && c.Distance > 3f) continue;
                            if (Claims(externalClaims, c.Id) != 0) continue;
                            if (Claims(currentClaims, c.Id) >= 2) continue;   // review 3: no temp pile-on
                            // ai141: do not temp-switch to another blocker -- the
                            // point is to hit someone who is not turtling.
                            if (combat.HoldsBlock?.Invoke(c.Id) == true || combat.CanAttack?.Invoke(f.Id, c.Id) != true) continue;
                            bool free = Claims(currentClaims, c.Id) == 0;
                            float sc = c.Grade * (free ? 1.6f : 0.5f) * (c.Flank ? FlankFormationPenalty : 1f);
                            if (sc > bestScore) { bestScore = sc; best = c.Id; }
                        }
                        if (best >= 0)
                        {
                            _temp[f.Id] = new TempState
                            {
                                TempTarget = best, Primary = f.Current,
                                Until = float.MaxValue, Started = -1f
                            };
                            picks[i] = best;
                            fixedPick[i] = true;
                            whyOf[i] = $"temp:switch(#{best})";
                            // review 3b: reserve the temp pick in-pass so a second
                            // agent cannot select the same temp target on stale claims
                            AddClaim(currentClaims, best, +1);
                            continue;
                        }
                    }
                }

                bool peel = peeling[i];
                if (keepAllowed[i] && (engaged[i] || strikingMatchup[i]) && (!peel || f.CurrentIncoming))
                {
                    // Physical combat survives small spacing/intent fluctuations.
                    picks[i] = f.Current;
                    fixedPick[i] = true;
                    whyOf[i] = $"keep:combat-engagement(with=#{f.Current})";
                    continue;
                }
                if (keepAllowed[i] && HoldActive(f) && !peel)
                {
                    picks[i] = f.Current;
                    fixedPick[i] = true;
                    whyOf[i] = $"hold:write-hold(age={f.HoldAge:F2})";
                    continue;
                }
                bool exposed = !CurrentThreat(f, options[i]) && Array.Exists(options[i],
                    c => c.Distance <= 1.6f && (Threat(c) == 2 || (c.Incoming && c.Front < -0.5f)));
                if (keepAllowed[i] && !f.CurrentBlocked && !peel && !exposed && InMeleeContact(f, options[i]))
                {
                    picks[i] = f.Current;
                    fixedPick[i] = true;
                    whyOf[i] = $"keep:melee-contact(with=#{f.Current})";
                    continue;
                }
            }

            // --- ranked suggestion list per free fighter (tiered rules) ---
            for (int i = 0; i < n; i++)
            {
                if (fixedPick[i]) continue;
                Fighter f = fighters[i];
                rankedIds[i] = new List<int>();
                rankedScore[i] = new List<float>();
                rankedPri[i] = new List<int>();
                float approachRange = IncomingApproachRange(options[i], externalClaims);
                bool betterApproach = !engaged[i] && TryOption(options[i], f.Current, out Candidate oldApproach)
                    && Array.Exists(options[i], c => c.Id != f.Current && !c.Flank && c.Crossing <= oldApproach.Crossing
                        && Claims(currentClaims, c.Id) == 0 && Claims(externalClaims, c.Id) == 0
                        && c.Distance + 1.5f < oldApproach.Distance && c.Grade > oldApproach.Grade * 1.35f);
                foreach (Candidate c in options[i])
                {
                    bool immediate = IncomingThreat(f, c) && (!strikingMatchup[i] || c.Id == f.Current || c.RecentHit);
                    bool local = localOpening[i] && IsFrontMatchup(f, c);
                    bool incoming = !engaged[i] && c.Incoming && c.Distance <= approachRange && (!localOpening[i] || local);
                    bool relief = !engaged[i] && !strikingMatchup[i] && IsCloseRelief(c)
                        && (Claims(currentClaims, c.Id) == 0 || c.Id == f.Current);
                    if (Claims(externalClaims, c.Id) != 0 && !immediate) continue;
                    if (combat?.CanPursue?.Invoke(f.Id, c.Id) == false && !immediate) continue;
                    if (f.CurrentBlocked && c.Id == f.Current) continue;
                    bool help = c.PressuredAlly >= 0 && pressuredFor != null
                        && pressuredFor.TryGetValue(c.PressuredAlly, out float ps) && ps >= HelpSeconds
                        && c.Distance <= HelpMeters;
                    bool free = Claims(currentClaims, c.Id) == 0;
                    // ai141 log analysis: TARGET CHURN -- the incumbent must be
                    // sticky in the approach too. Incumbent = tier 2 (same as a
                    // free candidate), UNLESS it is a pile (2+ claims): a piled
                    // incumbent drops to tier 1 so a free enemy beats it.
                    bool incumbent = c.Id == f.Current;
                    bool incumbentPiled = incumbent && Claims(currentClaims, c.Id) >= 2;
                    int pri;
                    if (immediate) pri = 6;
                    else if (relief) pri = 5;
                    else if (incoming) pri = 4;
                    else if (help) pri = 3;
                    else if (incumbent) pri = incumbentPiled || betterApproach ? 1 : 2;
                    else if (free && EffectiveDistance(c) <= FreeEnemyMeters) pri = localOpening[i] && !local ? 1 : 2;
                    else pri = 0;
                    float grade = c.Grade * (c.Flank ? FlankFormationPenalty : 1f);
                    if (f.BackLine && c.Flank && c.Distance > 3f && c.Id != f.Current && !incoming && !relief)
                        grade *= 0.5f;
                    if (loneEnemies != null && loneEnemies.Contains(c.Id)) grade += LoneBonus;
                    rankedIds[i].Add(c.Id);
                    rankedScore[i].Add(grade);
                    rankedPri[i].Add(pri);
                }
                // Lexicographic ordering: grade can never cross a tier boundary.
                for (int a = 1; a < rankedScore[i].Count; a++)
                {
                    float sc = rankedScore[i][a];
                    int id = rankedIds[i][a], pri = rankedPri[i][a];
                    int b = a - 1;
                    while (b >= 0 && Better(pri, id == f.Current, sc, id,
                        rankedPri[i][b], rankedIds[i][b] == f.Current, rankedScore[i][b], rankedIds[i][b]))
                    {
                        rankedScore[i][b + 1] = rankedScore[i][b];
                        rankedIds[i][b + 1] = rankedIds[i][b];
                        rankedPri[i][b + 1] = rankedPri[i][b];
                        b--;
                    }
                    rankedScore[i][b + 1] = sc;
                    rankedIds[i][b + 1] = id;
                    rankedPri[i][b + 1] = pri;
                }
            }

            // --- centralized arbitration: best-scored claim wins, the loser
            //     takes its next suggestion. When every suggestion is claimed:
            //     join a 1v1 (2v1, lower tier), but never pile onto a target
            //     that already has 2+ committers -- hold/support instead
            //     (research/30 tier 6, GPT review B). ---
            // Reserve ALL published incumbents, not only fixed picks. Otherwise
            // an earlier actor can steal a later actor's still-live commitment.
            var claimed = new Dictionary<int, int>(externalClaims);
            for (int i = 0; i < n; i++)
            {
                AddClaim(claimed, fighters[i].Current, +1);
                reservedPrimary[i] = -1;
                if (_temp.TryGetValue(fighters[i].Id, out TempState state) && state.Primary != fighters[i].Current)
                {
                    AddClaim(claimed, state.Primary, +1);
                    reservedPrimary[i] = state.Primary;
                }
            }
            for (int i = 0; i < n; i++)
            {
                if (!fixedPick[i]) continue;
                AddClaim(claimed, fighters[i].Current, -1);
                AddClaim(claimed, reservedPrimary[i], -1);
                AddClaim(claimed, picks[i], +1);
                if (_temp.TryGetValue(fighters[i].Id, out TempState ts1)
                    && ts1.Primary != picks[i])
                    AddClaim(claimed, ts1.Primary, +1);
            }

            var order = new List<(float score, int fi)>();
            for (int i = 0; i < n; i++)
            {
                if (fixedPick[i]) { _switchIntent.Remove(fighters[i].Id); continue; }
                if (rankedIds[i] == null || rankedIds[i].Count == 0)
                {
                    picks[i] = -2;
                    whyOf[i] = "hold:no-valid-suggestion";
                    AddClaim(claimed, fighters[i].Current, -1);
                    continue;
                }
                order.Add((rankedScore[i][0], i));
            }
            order.Sort((a, b) =>
            {
                int ai = a.fi, bi = b.fi;
                if (ai == bi) return 0;
                if (Better(rankedPri[ai][0], rankedIds[ai][0] == fighters[ai].Current, a.score, fighters[ai].Id,
                    rankedPri[bi][0], rankedIds[bi][0] == fighters[bi].Current, b.score, fighters[bi].Id)) return -1;
                return 1;
            });

            foreach (var item in order)
            {
                int i = item.fi;
                Fighter f = fighters[i];
                AddClaim(claimed, f.Current, -1);
                int chosen = -1, chosenPri = 0;
                bool shared = false;
                // Iterate in explicit tier order: an incoming combat threat outranks an
                // unclaimed free enemy, HELP (3) may join up to a 2v1, and the
                // free/grade tiers only take unclaimed targets.
                for (int k = 0; k < rankedIds[i].Count; k++)
                {
                    int id = rankedIds[i][k];
                    int pri = rankedPri[i][k];
                    int cnt = claimed.TryGetValue(id, out int c0) ? c0 : 0;
                    if (pri >= 6)
                    {
                        chosen = id; chosenPri = pri; shared = cnt > 0;
                        break;
                    }
                    if (pri == 5)
                    {
                        if (cnt == 0) { chosen = id; chosenPri = pri; break; }
                        continue;
                    }
                    if (pri >= 3)
                    {
                        if (cnt < 2) { chosen = id; chosenPri = pri; shared = cnt > 0; break; }
                        continue;
                    }
                    if (cnt == 0 || (id == f.Current && cnt < 2))
                    {
                        chosen = id; chosenPri = pri;
                        break;
                    }
                }
                if (chosen < 0)
                {
                    // review 2: scan EVERY suggestion for a shareable one -- a
                    // candidate with <= 1 committer (joining a 1v1 -> 2v1), or
                    // an INCOMING target (priority 4: an enemy attacking me is
                    // answered even if others are on it -- the one defined
                    // exception to the attacker cap). Nothing shareable -> hold.
                    int shareId = -1, sharePri = 0, shareClaims = 0;
                    // ai142: the share fallback must prefer the incumbent if it
                    // is shareable -- otherwise the agent bounced between share
                    // candidates every pass as their grades fluctuated.
                    for (int k = 0; k < rankedIds[i].Count; k++)
                    {
                        if (rankedIds[i][k] != f.Current) continue;
                        int cntI = claimed.TryGetValue(f.Current, out int cci) ? cci : 0;
                        if (cntI <= 1 || rankedPri[i][k] >= 6)
                        {
                            shareId = f.Current; sharePri = rankedPri[i][k]; shareClaims = cntI;
                        }
                        break;
                    }
                    if (shareId < 0)
                    for (int k = 0; k < rankedIds[i].Count; k++)
                    {
                        int id = rankedIds[i][k];
                        int cnt = claimed.TryGetValue(id, out int cc0) ? cc0 : 0;
                        bool incomingExc = rankedPri[i][k] >= 6;
                        if (cnt <= 1 || incomingExc)
                        {
                            shareId = id; sharePri = rankedPri[i][k]; shareClaims = cnt;
                            break;
                        }
                    }
                    if (shareId >= 0)
                    {
                        chosen = shareId;
                        chosenPri = sharePri;
                        shared = true;
                    }
                    else
                    {
                        int bestId = rankedIds[i][0];
                        int claimsOnBest = claimed.TryGetValue(bestId, out int bc) ? bc : 0;
                        picks[i] = -2;   // sentinel: explicit hold/support (publisher honors it)
                        whyOf[i] = $"hold:support(no-free,best=#{bestId},claims={claimsOnBest})";
                        Log($"[HOLD] #{f.Id} no shareable suggestion (best=#{bestId} claims={claimsOnBest}) -> hold/support");
                        continue;
                    }
                }
                if (chosen != f.Current && chosenPri < 6 && keepAllowed[i] && !peeling[i] && !f.CurrentBlocked && f.Current >= 0
                    && rankedIds[i].Contains(f.Current) && Claims(claimed, f.Current) < 2)
                {
                    if (!_switchIntent.TryGetValue(f.Id, out var intent) || intent.Target != chosen)
                        _switchIntent[f.Id] = (chosen, now);
                    if (!_switchIntent.TryGetValue(f.Id, out intent) || now - intent.Since < SwitchConfirmSeconds)
                    {
                        chosen = f.Current;
                        chosenPri = PriorityOf(rankedIds[i], rankedPri[i], chosen);
                        shared = Claims(claimed, chosen) > 0;
                    }
                }
                else _switchIntent.Remove(f.Id);
                picks[i] = chosen;
                claimed[chosen] = (claimed.TryGetValue(chosen, out int cc) ? cc : 0) + 1;
                string tier = TierLabel(chosenPri, chosen == f.Current);
                whyOf[i] = shared && chosenPri < 3 ? $"commit:share(#{chosen})" : $"commit:{tier}(#{chosen})";
                if (shared)
                    Log($"[ARBIT] #{f.Id} claim #{chosen} shared tier={tier}");
                if (chosen != f.Current)
                {
                    var sugg = new List<string>();
                    for (int k = 0; k < rankedIds[i].Count && k < 3; k++)
                        sugg.Add($"#{rankedIds[i][k]}({TierLabel(rankedPri[i][k], rankedIds[i][k] == f.Current)})");
                    Log($"[SUGGEST] #{f.Id} cand=[{string.Join(",", sugg)}] lone=[{LoneList(loneEnemies, rankedIds[i])}]");
                    Log($"[COMMIT] #{f.Id} -> #{chosen} reason={whyOf[i]}");
                }
                if ((chosenPri == 3 || chosenPri == 5) && chosen != f.Current)
                {
                    int ally = -1;
                    if (TryFindCandidate(options[i], chosen, out Candidate hc)) ally = hc.PressuredAlly;
                    Log($"[HELP] #{f.Id} -> #{chosen} pressuredAlly={ally}");
                }
            }

            // write the reasons back so the [MCAG] rows show the commitment tier
            for (int i = 0; i < n; i++)
            {
                if (whyOf[i] != null) fighters[i].Why = whyOf[i];
            }
            return picks;
        }

        private static bool Better(int priority, bool incumbent, float grade, int id,
            int otherPriority, bool otherIncumbent, float otherGrade, int otherId)
            => priority != otherPriority ? priority > otherPriority
                : incumbent != otherIncumbent ? incumbent
                : grade != otherGrade ? grade > otherGrade : id < otherId;

        private static int PriorityOf(List<int> ids, List<int> priorities, int id)
        {
            int index = ids.IndexOf(id);
            return index >= 0 ? priorities[index] : 0;
        }

        private static float DistanceTo(Candidate[] options, int id)
            => TryOption(options, id, out Candidate c) ? c.Distance : float.MaxValue;

        private static string TierLabel(int pri, bool incumbent)
            => pri >= 6 ? "threat" : pri == 5 ? "cover" : pri >= 4 ? "incoming" : pri >= 3 ? "help" : incumbent ? "keep" : pri > 0 ? "free" : "grade";

        private static bool IsFrontMatchup(Fighter f, Candidate c)
            => !c.Flank && c.Distance <= ManagedGroupTactics.LocalMatchupRange(f.Reach);

        private static bool TryFindCandidate(Candidate[] options, int id, out Candidate found)
        {
            for (int i = 0; i < options.Length; i++)
                if (options[i].Id == id) { found = options[i]; return true; }
            found = default;
            return false;
        }

        private static string LoneList(HashSet<int> loneEnemies, List<int> ids)
        {
            if (loneEnemies == null || loneEnemies.Count == 0 || ids == null) return "-";
            var list = new List<string>();
            for (int k = 0; k < ids.Count && k < 3; k++)
                if (loneEnemies.Contains(ids[k])) list.Add($"#{ids[k]}");
            return list.Count > 0 ? string.Join(",", list) : "-";
        }
    }
}
