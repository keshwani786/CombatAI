using System;
using System.Collections.Generic;
using TaleWorlds.MountAndBlade;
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
    //   mutual   -- enemy targets me -> I keep/target him (fixed)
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
        private const int MaxLogs = 900;

        private struct TempState
        {
            public int TempTarget, Primary;
            public float Until, Started;
        }
        private static readonly Dictionary<int, TempState> _temp = new Dictionary<int, TempState>();
        private static readonly Dictionary<int, float> _tempCooldown = new Dictionary<int, float>();
        private static int _logCount;

        internal static void Reset()
        {
            _temp.Clear();
            _tempCooldown.Clear();
            _logCount = 0;
        }

        private static void Log(string line)
        {
            if (_logCount >= MaxLogs) return;
            _logCount++;
            CombatAiLog.Log(line);
        }

        private static bool TargetHoldsBlock(Agent a)
        {
            if (a == null) return false;
            try
            {
                Agent.ActionStage st = a.GetCurrentActionStage(1);
                return st == Agent.ActionStage.Defend || st == Agent.ActionStage.DefendParry;
            }
            catch (Exception) { return false; }
        }

        private static bool AgentLive(Dictionary<int, Agent> byId, int id)
        {
            if (byId == null || !byId.TryGetValue(id, out Agent a) || a == null) return false;
            try { return a.IsActive() && a.Health > 0f; }
            catch (Exception) { return false; }
        }

        internal static int[] Commit(Fighter[] fighters, Dictionary<int, int> externalClaims,
            Dictionary<int, float> pressuredFor, HashSet<int> loneEnemies, float now,
            Dictionary<int, Agent> agentById, Func<int, int, float, bool> struckSince)
        {
            int n = fighters.Length;
            int[] picks = new int[n];
            Candidate[][] options = new Candidate[n][];
            for (int i = 0; i < n; i++) options[i] = SortedCopy(fighters[i].Options);

            // Teammate claims from the CURRENT matrix state: who is already
            // committed to whom -- the "free enemy" rule reads this.
            var currentClaims = new Dictionary<int, int>();
            for (int i = 0; i < n; i++)
            {
                AddClaim(currentClaims, fighters[i].Current, +1);
                // research/30 (GPT review F): a temp switch publishes the temp
                // target in the matrix, but the PRIMARY commitment must stay
                // claimed -- teammates must not see it as a free enemy while
                // its attacker reacts to someone else.
                if (_temp.TryGetValue(fighters[i].Id, out TempState ts0)
                    && ts0.Primary >= 0 && ts0.Primary != fighters[i].Current)
                    AddClaim(currentClaims, ts0.Primary, +1);
            }

            var fixedPick = new bool[n];
            var rankedIds = new List<int>[n];
            var rankedScore = new List<float>[n];
            var rankedPri = new List<int>[n];
            var whyOf = new string[n];

            for (int i = 0; i < n; i++)
            {
                picks[i] = -1;
                Fighter f = fighters[i];

                // A joint/excursion pick (legacy machinery) stays fixed.
                if (f.JointPick >= 0)
                {
                    picks[i] = f.JointPick;
                    fixedPick[i] = true;
                    whyOf[i] = f.Why ?? "joint:unspecified";
                    continue;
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
                    bool expired = now >= ts.Until;
                    bool hit = struckSince != null && struckSince(f.Id, ts.TempTarget, ts.Started);
                    bool tempAlive = AgentLive(agentById, ts.TempTarget);
                    if (expired || hit || !tempAlive)
                    {
                        string reason = expired ? "expired" : hit ? "hit" : "invalid";
                        _temp.Remove(f.Id);
                        // ai141: a temp switch that never landed a hit costs a
                        // longer cooldown than one that hit (91% expired in the log).
                        _tempCooldown[f.Id] = now + (hit ? TempCooldownSeconds : TempCooldownSeconds * 1.5f);
                        int primary = ts.Primary;
                        if (primary >= 0 && primary != ts.TempTarget && AgentLive(agentById, primary))
                        {
                            picks[i] = primary;
                            fixedPick[i] = true;
                            whyOf[i] = $"temp-end:return-primary(#{primary},{reason})";
                            Log($"[TEMP-END] #{f.Id} -> #{primary} reason={reason}");
                            continue;
                        }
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
                if (f.Current >= 0 && agentById != null
                    && TryOption(options[i], f.Current, out Candidate curC)
                    && EffectiveDistance(curC) <= TempTriggerRange
                    && agentById.TryGetValue(f.Current, out Agent curAgent) && TargetHoldsBlock(curAgent))
                {
                    _tempCooldown.TryGetValue(f.Id, out float cd);
                    if (now >= cd)
                    {
                        int best = -1;
                        float bestScore = float.MinValue;
                        foreach (Candidate c in options[i])
                        {
                            if (c.Id == f.Current) continue;
                            if (c.Distance > TempCandidateMeters) continue;
                            if (f.BackLine && c.Flank && c.Distance > 3f) continue;
                            if (Claims(externalClaims, c.Id) != 0) continue;
                            if (Claims(currentClaims, c.Id) >= 2) continue;   // review 3: no temp pile-on
                            // ai141: do not temp-switch to another blocker -- the
                            // point is to hit someone who is not turtling.
                            if (agentById != null && agentById.TryGetValue(c.Id, out Agent tca) && TargetHoldsBlock(tca))
                                continue;
                            bool free = Claims(currentClaims, c.Id) == 0;
                            float sc = c.Grade * (free ? 1.6f : 0.5f) * (c.Flank ? FlankFormationPenalty : 1f);
                            if (sc > bestScore) { bestScore = sc; best = c.Id; }
                        }
                        if (best >= 0)
                        {
                            _temp[f.Id] = new TempState
                            {
                                TempTarget = best, Primary = f.Current,
                                Until = now + TempWindowSeconds, Started = now
                            };
                            picks[i] = best;
                            fixedPick[i] = true;
                            whyOf[i] = $"temp:switch(#{best})";
                            // review 3b: reserve the temp pick in-pass so a second
                            // agent cannot select the same temp target on stale claims
                            AddClaim(currentClaims, best, +1);
                            Log($"[TEMP] #{f.Id} primary=#{f.Current} temp=#{best} reason=target-blocking until={TempWindowSeconds:F1}s");
                            continue;
                        }
                    }
                }

                if (f.CurrentIncoming && f.Current >= 0)
                {
                    // mutual engagement: the enemy targets me -> I target him
                    picks[i] = f.Current;
                    fixedPick[i] = true;
                    whyOf[i] = $"keep:mutual-engagement(with=#{f.Current})";
                    continue;
                }
                if (HoldActive(f))
                {
                    picks[i] = f.Current;
                    fixedPick[i] = true;
                    whyOf[i] = $"hold:write-hold(age={f.HoldAge:F2})";
                    continue;
                }
                bool exposed = !CurrentThreat(f, options[i]) && Array.Exists(options[i],
                    c => c.Distance <= 1.6f && (Threat(c) == 2 || (c.Incoming && c.Front < -0.5f)));
                if (!exposed && InMeleeContact(f, options[i]))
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
                foreach (Candidate c in options[i])
                {
                    if (Claims(externalClaims, c.Id) != 0) continue;
                    if (f.BackLine && c.Flank && c.Distance > 3f) continue;
                    // ai142 (bug 3): incoming = the enemy's committed matrix
                    // target is me -- no distance gate (the 15 m gate made the
                    // tier toggle as the pair moved around 15 m).
                    bool incoming = c.Incoming;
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
                    if (incoming) pri = 4;
                    else if (help) pri = 3;
                    else if (incumbent) pri = incumbentPiled ? 1 : 2;
                    else if (free && EffectiveDistance(c) <= FreeEnemyMeters) pri = 2;
                    else pri = 0;
                    float grade = c.Grade * (c.Flank ? FlankFormationPenalty : 1f);
                    if (loneEnemies != null && loneEnemies.Contains(c.Id)) grade += LoneBonus;
                    float score = pri * 10f + grade;
                    // ai142: IN-TIER STICKINESS -- the incumbent must win within
                    // its own tier. In the 20v20 the help tier had several
                    // candidates and the agent bounced between them every pass
                    // (the 0.25 grade margin was too small). +5 stays below the
                    // 10-point tier gap, so a higher tier still wins.
                    if (incumbent && !incumbentPiled) score += 5f;
                    rankedIds[i].Add(c.Id);
                    rankedScore[i].Add(score);
                    rankedPri[i].Add(pri);
                }
                // insertion sort descending by score (lists are tiny)
                for (int a = 1; a < rankedScore[i].Count; a++)
                {
                    float sc = rankedScore[i][a];
                    int id = rankedIds[i][a], pri = rankedPri[i][a];
                    int b = a - 1;
                    while (b >= 0 && rankedScore[i][b] < sc)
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
            var claimed = new Dictionary<int, int>();   // target id -> committer count
            for (int i = 0; i < n; i++)
            {
                if (fixedPick[i] && picks[i] >= 0)
                    claimed[picks[i]] = claimed.TryGetValue(picks[i], out int fc) ? fc + 1 : 1;
                // review 2: the PRIMARY stays reserved during a temp switch in
                // the arbitration table too, not only in the ranking claims --
                // a teammate must not claim it while its attacker is away.
                if (_temp.TryGetValue(fighters[i].Id, out TempState ts1)
                    && ts1.Primary >= 0 && ts1.Primary != picks[i])
                    claimed[ts1.Primary] = claimed.TryGetValue(ts1.Primary, out int pc1) ? pc1 + 1 : 1;
            }

            var order = new List<(float score, int fi)>();
            for (int i = 0; i < n; i++)
            {
                if (fixedPick[i] || rankedIds[i] == null || rankedIds[i].Count == 0) continue;
                order.Add((rankedScore[i][0], i));
            }
            order.Sort((a, b) => a.score != b.score ? b.score.CompareTo(a.score) : a.fi.CompareTo(b.fi));

            foreach (var item in order)
            {
                int i = item.fi;
                Fighter f = fighters[i];
                int chosen = -1, chosenPri = 0;
                bool shared = false;
                // review 3: iterate in tier order (ranked list is score-sorted,
                // priority first) -- an INCOMING enemy (priority 4) outranks an
                // unclaimed free enemy, HELP (3) may join up to a 2v1, and the
                // free/grade tiers only take unclaimed targets.
                for (int k = 0; k < rankedIds[i].Count; k++)
                {
                    int id = rankedIds[i][k];
                    int pri = rankedPri[i][k];
                    int cnt = claimed.TryGetValue(id, out int c0) ? c0 : 0;
                    if (pri >= 4)
                    {
                        chosen = id; chosenPri = pri; shared = cnt > 0;
                        break;
                    }
                    if (pri >= 3)
                    {
                        if (cnt < 2) { chosen = id; chosenPri = pri; shared = cnt > 0; break; }
                        continue;
                    }
                    if (cnt == 0)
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
                        if (cntI <= 1 || rankedPri[i][k] >= 4)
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
                        bool incomingExc = rankedPri[i][k] >= 4;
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
                picks[i] = chosen;
                claimed[chosen] = (claimed.TryGetValue(chosen, out int cc) ? cc : 0) + 1;
                string tier = TierLabel(chosenPri, chosen == f.Current);
                whyOf[i] = shared ? $"commit:share(#{chosen})" : $"commit:{tier}(#{chosen})";
                if (shared)
                    Log($"[ARBIT] #{f.Id} claim #{chosen} shared (no free candidate)");
                if (chosen != f.Current)
                {
                    var sugg = new List<string>();
                    for (int k = 0; k < rankedIds[i].Count && k < 3; k++)
                        sugg.Add($"#{rankedIds[i][k]}({TierLabel(rankedPri[i][k], rankedIds[i][k] == f.Current)})");
                    Log($"[SUGGEST] #{f.Id} cand=[{string.Join(",", sugg)}] lone=[{LoneList(loneEnemies, rankedIds[i])}]");
                    Log($"[COMMIT] #{f.Id} -> #{chosen} reason={whyOf[i]}");
                }
                if (chosenPri == 3 && chosen != f.Current)
                {
                    int ally = -1;
                    if (TryFindCandidate(options[i], chosen, out Candidate hc)) ally = hc.PressuredAlly;
                    Log($"[HELP] #{f.Id} -> #{chosen} pressuredAlly={ally}");
                }
            }

            // write the reasons back so the [MCAG] rows show the commitment tier
            for (int i = 0; i < n; i++)
                if (whyOf[i] != null) fighters[i].Why = whyOf[i];
            return picks;
        }

        private static string TierLabel(int pri, bool incumbent)
            => pri >= 4 ? "incoming" : pri >= 3 ? "help" : incumbent ? "keep" : pri == 2 ? "free" : "grade";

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
