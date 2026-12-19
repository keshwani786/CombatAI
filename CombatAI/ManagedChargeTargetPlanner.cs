using System.Collections.Generic;

namespace CombatAI
{
    internal static class ManagedChargeTargetPlanner
    {
        // Ordinary switches settle first. A clear exchange, an exposed fighter,
        // or a pileup can bypass this timer, but not a committed attack.
        private const float HoldSeconds = 1.2f;
        // A coordinated exchange between the same pair cannot re-trigger inside
        // this window. Without it the symmetric grade test passes in both
        // directions and the swap undoes itself on the very next pass.
        private const float SwapCooldownSeconds = 1.5f;
        private const float ExchangeLockSeconds = 4f;
        private const float SwitchMargin = 1.35f;
        internal const float NearbyMeters = 4f;
        // Mutual engagement range: an enemy attacking this fighter inside this
        // range is paired with it in the same pass. There is no closer fallback.
        internal const float MutualPairMeters = 15f;
        internal const float IncomingMeters = MutualPairMeters;
        // A free enemy inside this range must be taken instead of doubling up.
        internal const float FreeEnemyMeters = 15f;
        // Helping an ally under a 2v1 is considered out to this range.
        internal const float HelpMeters = 20f;
        internal const float RecentHitMeters = 3f;
        internal const float ReliefMeters = 3.25f;
        // Melee contact: closer than this the fight has physically begun and the
        // target is kept. Weapon reach (1.55 m) is the wrong scale -- real
        // fighting spacing is 1.5-3.5 m, so reach-tested "melee front" almost
        // never holds and fighters in combat were treated as still approaching,
        // where sub-meter approach-cost noise rearranged them every pass (ai135).
        internal const float MeleeStickMeters = 3.25f;
        private const float ReliefPathMeters = 4f;
        private const float PeelReliefMeters = FreeEnemyMeters;
        private const float PeelReliefPathMeters = FreeEnemyMeters + 3f;

        internal sealed class Fighter
        {
            public int Id, Team, Current = -1, OpeningPartner = -1;
            public bool Held;
            public bool CurrentInMeleeFront;
            public bool CurrentIncoming, CurrentBlocked, PendingNearby;
            public float Reach = 1.55f;
            public int JointPick = -2;
            public bool BackLine = false;   // set by the publisher (team line depth)
            public bool PendingWrite;
            public string Why, HeldReason;
            public List<string> Rejects;

            public int HoldTarget = -1;
            public float HoldAge = float.MaxValue;
            public Candidate[] Options;
        }

        // Cross-pass memory of which fighter pairs executed a coordinated
        // exchange, keyed by ordered agent-id pair so the reversal of a swap
        // hits the same cooldown as the swap itself.
        internal sealed class SwapMemory
        {
            private readonly Dictionary<long, float> _at = new Dictionary<long, float>();
            private static long Key(int a, int b)
                => a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
            internal bool Cooling(int a, int b, float now)
                => _at.TryGetValue(Key(a, b), out float t) && now - t < SwapCooldownSeconds;
            // Per-fighter lock. A pair cooldown is not enough: the approach cost
            // depends on positions, so after an exchange the reverse can look
            // like an improvement again a moment later and the pair flips
            // forever. A fighter that just exchanged waits this long.
            private readonly Dictionary<int, float> _exchangedAt = new Dictionary<int, float>();
            internal bool ExchangeLocked(int id, float now)
                => _exchangedAt.TryGetValue(id, out float t) && now - t < ExchangeLockSeconds;
            internal void MarkExchanged(int id, float now) => _exchangedAt[id] = now;
            internal void Record(int a, int b, float now) => _at[Key(a, b)] = now;
            internal void Prune(float now)
            {
                if (_exchangedAt.Count >= 64)
                {
                    var stale = new List<int>();
                    foreach (KeyValuePair<int, float> pair in _exchangedAt)
                        if (now - pair.Value > 30f) stale.Add(pair.Key);
                    foreach (int id in stale) _exchangedAt.Remove(id);
                }
                if (_at.Count < 64) return;
                var dead = new List<long>();
                foreach (KeyValuePair<long, float> pair in _at)
                    if (now - pair.Value > 30f) dead.Add(pair.Key);
                foreach (long key in dead) _at.Remove(key);
            }
            internal void Clear()
            {
                _at.Clear();
                _exchangedAt.Clear();
            }
        }

        // Joint-planned fighters and attack-stage fighters cannot be steered by
        // the pairwise passes; soft write holds are handled by CanTrade instead.
        private static bool Locked(Fighter f) => f.Held || f.JointPick >= 0;

        internal static bool HoldActive(Fighter f)
            => !f.CurrentBlocked && f.HoldTarget >= 0 && f.HoldTarget == f.Current && f.HoldAge < HoldSeconds;

        internal readonly struct Candidate
        {
            public readonly int Id, PressuredAlly;
            public readonly float Grade, Distance, Front, ProjectedDistance, PathDistance;
            public readonly int Crossing;
            public readonly bool Flank;
            // Distance if both keep their current movement for a short lead.
            public readonly float LeadDistance;
            public readonly bool Incoming, RecentHit;
            public Candidate(int id, float grade, float distance, float front, bool incoming, bool recentHit = false,
                float projectedDistance = -1f, float pathDistance = -1f, int pressuredAlly = -1, int crossing = 0,
                float leadDistance = -1f, bool flank = false)
            {
                Id = id;
                Grade = grade;
                Distance = distance;
                Front = front;
                Incoming = incoming;
                RecentHit = recentHit;
                ProjectedDistance = projectedDistance >= 0f ? projectedDistance : distance;
                PathDistance = pathDistance >= 0f ? pathDistance : distance;
                PressuredAlly = pressuredAlly;
                Crossing = crossing;
                Flank = flank;
                LeadDistance = leadDistance >= 0f ? leadDistance : distance;
            }

            public Candidate WithPathDistance(float pathDistance)
                => new Candidate(Id, Grade, Distance, Front, Incoming, RecentHit, ProjectedDistance, pathDistance, PressuredAlly, Crossing, LeadDistance, Flank);
        }

        internal static int Threat(Candidate c)
            => c.RecentHit && c.Distance <= RecentHitMeters ? 2 : 0;

        // Relief and cost use the nearer of the current and predicted
        // distance: a route that closes inside the window next tick counts
        // now, so the exchange is not lost to the reaction delay.
        internal static float EffectiveDistance(Candidate c) => System.Math.Min(c.Distance, c.LeadDistance);

        internal static bool LocalRelief(Candidate c) => EffectiveDistance(c) <= ReliefMeters && c.PathDistance <= ReliefPathMeters;

        // Peeling off a double-up may reach a little further than a normal
        // switch: any free enemy close to the scrum beats doubling up.
        internal static bool PeelRelief(Candidate c) => EffectiveDistance(c) <= PeelReliefMeters && c.PathDistance <= PeelReliefPathMeters;

        private static bool CanRelieveAlly(Candidate c) => c.PressuredAlly >= 0 && c.Distance <= HelpMeters;

        // Who peels: a recent hit first, then an enemy actually attacking the
        // peeler, then an enemy attacking an ally.
        private static int PeelPriority(Candidate c)
            => Threat(c) * 4 + (c.Incoming ? 2 : 0) + (CanRelieveAlly(c) ? 1 : 0);

        private static float ApproachCost(Fighter f, Candidate c)
        {
            // Measure only the work left to get into melee: some lead on a
            // moving target, extra walking around obstacles, and turning.
            float closing = System.Math.Max(0f, EffectiveDistance(c) * 0.65f + c.ProjectedDistance * 0.35f - f.Reach);
            float detour = 0.7f * System.Math.Max(0f, c.PathDistance - c.Distance - 0.15f);
            // A teammate standing on the way is a detour: walking through them
            // costs more than an equally close route, so exchanging with them
            // or taking a clear enemy is preferred.
            float crossing = CrossingPenalty * System.Math.Min(c.Crossing, 2);
            return closing + detour + 0.55f * (1f - c.Front) + crossing;
        }

        // True when the current target is close enough that the fighter is
        // fighting it rather than walking to it. Sticky fighters are never
        // rearranged by geometric passes; only structural rules move them
        // (mutual self-defence, anti-pile peel, invalid target).
        internal static bool InMeleeContact(Fighter f, Candidate[] options)
            => f.Current >= 0 && TryOption(options, f.Current, out Candidate c) && EffectiveDistance(c) <= MeleeStickMeters;

        private static bool CanTrade(Fighter f, Candidate old, Candidate next, float gain)
        {
            if (!LocalRelief(next) || next.Front < -0.35f || gain < -0.12f) return false;
            // Don't give a fighter a worse matchup while their current
            // opponent is landing blows from inside melee reach.
            if (old.RecentHit && old.Distance <= f.Reach && gain < 0f) return false;
            return !HoldActive(f) || (f.HoldAge >= 0.45f && gain >= 0f);
        }

        internal static bool CurrentThreat(Fighter f, Candidate[] options)
            => !f.CurrentBlocked && (f.CurrentIncoming || (TryOption(options, f.Current, out Candidate old) && Threat(old) != 0));

        // Plan both sides of an opening from the same geometry snapshot. This
        // is a one-pass preference, not a new input to the live threat signal.
        internal static void SeedOpenings(List<Fighter> roster, Dictionary<int, Dictionary<int, int>> externalByTeam)
        {
            var open = new Dictionary<int, Fighter>();
            var covered = new Dictionary<int, HashSet<int>>();
            foreach (Fighter f in roster)
            {
                f.OpeningPartner = -1;
                if (!covered.TryGetValue(f.Team, out HashSet<int> claims))
                    covered[f.Team] = claims = new HashSet<int>();
                if (externalByTeam.TryGetValue(f.Team, out Dictionary<int, int> external))
                    foreach (int id in external.Keys) claims.Add(id);
                if (f.Current >= 0) claims.Add(f.Current);
                if (f.Held || f.Current >= 0) continue;
                bool underThreat = false;
                foreach (Candidate c in f.Options ?? System.Array.Empty<Candidate>())
                    if (Threat(c) != 0) { underThreat = true; break; }
                if (!underThreat) open.Add(f.Id, f);
            }

            var pairs = new List<(float strength, Fighter first, Fighter second)>();
            foreach (Fighter f in open.Values)
                foreach (Candidate c in f.Options)
                    if (c.Id > f.Id && open.TryGetValue(c.Id, out Fighter enemy) && f.Team != enemy.Team
                        && !covered[f.Team].Contains(enemy.Id) && !covered[enemy.Team].Contains(f.Id)
                        && TryOption(enemy.Options ?? System.Array.Empty<Candidate>(), f.Id, out Candidate reverse))
                        pairs.Add((System.Math.Min(c.Grade, reverse.Grade), f, enemy));
            pairs.Sort((a, b) => a.strength != b.strength ? b.strength.CompareTo(a.strength)
                : a.first.Id != b.first.Id ? a.first.Id.CompareTo(b.first.Id) : a.second.Id.CompareTo(b.second.Id));
            foreach (var pair in pairs)
            {
                if (pair.first.OpeningPartner >= 0 || pair.second.OpeningPartner >= 0) continue;
                pair.first.OpeningPartner = pair.second.Id;
                pair.second.OpeningPartner = pair.first.Id;
            }
        }

        internal static float Grade(float distance, float projected, float front, bool incumbent)
        {
            float alignment = 1f + 1.5f * System.Math.Max(0f, front) * System.Math.Max(0f, front);
            float reach = distance <= 1f ? 1.35f : 1f;
            return alignment * reach * (incumbent ? 1.15f : 1f) / ((0.65f + distance) * (0.65f + projected));
        }

        // Joint reassignment for a small local melee group (up to six fighters
        // in mutual reach across both teams). The whole group is solved as one
        // assignment, so a crossed 2v2 can switch all four fighters in the same
        // pass or stay put. A fighter may leave its current enemy only if that
        // enemy, when it is also a group member and was attacking or fighting
        // the mover, moves in the same plan.
        private const int MaxJointMembers = 6;
        private const int JointOptionsPerMember = 4;
        private const float JointMinSaving = 0.5f;
        private const float JointFairnessTolerance = 0.3f;
        private const float DoubleUpPenalty = 1.5f;
        private const float CrossingPenalty = 0.8f;

        internal sealed class JointPlan
        {
            public int[] Ids, Targets;
            public int[] AllIds, AllTargets;
            public float Saving;
        }

        private static float ThreatBonus(Candidate c)
            => (Threat(c) == 2 ? 0.8f : Threat(c) == 1 ? 0.5f : 0f) + (CanRelieveAlly(c) ? 0.3f : 0f);

        private static float JointCost(Fighter f, Candidate c) => ApproachCost(f, c) - ThreatBonus(c);

        // A joint group is only incomplete when a member has no publication AND
        // its engine target is not already the joint target. A member that is
        // already correct is satisfied and needs no write.
        internal static List<string> MissingJointMembers(JointPlan joint, System.Func<int, bool> published,
            System.Func<int, int> engineTarget)
        {
            var missing = new List<string>();
            for (int m = 0; m < joint.AllIds.Length; m++)
            {
                int id = joint.AllIds[m], target = joint.AllTargets[m];
                if (published(id) || engineTarget(id) == target) continue;
                missing.Add($"#{id}->#{target}");
            }
            return missing;
        }

        internal static string ConstantsSummary()
            => $"hold={HoldSeconds:F1}s swapCooldown={SwapCooldownSeconds:F1}s exchangeLock={ExchangeLockSeconds:F1}s " +
               $"mutualPair={MutualPairMeters:F0}m nearby={NearbyMeters:F1}m relief={ReliefMeters:F2}m " +
               $"peel={PeelReliefMeters:F0}m help={HelpMeters:F0}m jointMin={JointMinSaving:F2} fairness={JointFairnessTolerance:F2} " +
               $"doubleUp={DoubleUpPenalty:F1} crossing={CrossingPenalty:F1} meleeStick={MeleeStickMeters:F2}m";

        // ---- replay snapshot format (shared by the game log and the test tool) ----
        private static string F(float v)
            => float.IsInfinity(v) || v >= float.MaxValue / 2f ? "inf"
                : v.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

        private static float P(string s)
            => s == "inf" ? float.MaxValue : float.Parse(s, System.Globalization.CultureInfo.InvariantCulture);

        // One fighter, every planner input, key=value, lossless.
        internal static string FormatFighter(Fighter f)
        {
            var sb = new System.Text.StringBuilder(256);
            sb.Append("id=").Append(f.Id).Append(" team=").Append(f.Team).Append(" cur=").Append(f.Current)
              .Append(" pw=").Append(f.PendingWrite ? 1 : 0)
              .Append(" held=").Append(f.Held ? 1 : 0).Append(" hr=").Append(string.IsNullOrEmpty(f.HeldReason) ? "-" : f.HeldReason.Replace(' ', '_'))
              .Append(" front=").Append(f.CurrentInMeleeFront ? 1 : 0).Append(" inc=").Append(f.CurrentIncoming ? 1 : 0)
              .Append(" blk=").Append(f.CurrentBlocked ? 1 : 0).Append(" pend=").Append(f.PendingNearby ? 1 : 0)
              .Append(" reach=").Append(F(f.Reach)).Append(" hold=").Append(f.HoldTarget)
              .Append(" hage=").Append(F(f.HoldAge)).Append(" opts=");
            Candidate[] options = f.Options ?? System.Array.Empty<Candidate>();
            for (int i = 0; i < options.Length; i++)
            {
                Candidate c = options[i];
                if (i > 0) sb.Append('|');
                sb.Append(c.Id).Append(':').Append(F(c.Grade)).Append(':').Append(F(c.Distance)).Append(':').Append(F(c.Front))
                  .Append(':').Append(c.Incoming ? 1 : 0).Append(':').Append(c.RecentHit ? 1 : 0)
                  .Append(':').Append(F(c.ProjectedDistance)).Append(':').Append(F(c.PathDistance))
                  .Append(':').Append(c.PressuredAlly).Append(':').Append(c.Crossing).Append(':').Append(F(c.LeadDistance));
            }
            if (options.Length == 0) sb.Append('-');
            return sb.ToString();
        }

        internal static bool TryParseFighter(string line, out Fighter fighter)
        {
            fighter = null;
            try
            {
                var f = new Fighter();
                foreach (string token in line.Split(new[] { ' ' }, System.StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = token.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = token.Substring(0, eq), value = token.Substring(eq + 1);
                    switch (key)
                    {
                        case "id": f.Id = int.Parse(value); break;
                        case "team": f.Team = int.Parse(value); break;
                        case "cur": f.Current = int.Parse(value); break;
                        case "pw": f.PendingWrite = value == "1"; break;
                        case "held": f.Held = value == "1"; break;
                        case "hr": f.HeldReason = value == "-" ? null : value; break;
                        case "front": f.CurrentInMeleeFront = value == "1"; break;
                        case "inc": f.CurrentIncoming = value == "1"; break;
                        case "blk": f.CurrentBlocked = value == "1"; break;
                        case "pend": f.PendingNearby = value == "1"; break;
                        case "reach": f.Reach = P(value); break;
                        case "hold": f.HoldTarget = int.Parse(value); break;
                        case "hage": f.HoldAge = P(value); break;
                        case "opts":
                            var list = new List<Candidate>();
                            if (value != "-")
                                foreach (string option in value.Split('|'))
                                {
                                    string[] x = option.Split(':');
                                    list.Add(new Candidate(int.Parse(x[0]), P(x[1]), P(x[2]), P(x[3]), x[4] == "1", x[5] == "1",
                                        P(x[6]), P(x[7]), int.Parse(x[8]), int.Parse(x[9]), P(x[10])));
                                }
                            f.Options = list.ToArray();
                            break;
                    }
                }
                if (f.Options == null) f.Options = new Candidate[0];
                fighter = f;
                return true;
            }
            catch (System.Exception)
            {
                return false;
            }
        }

        internal static string FormatClaims(Dictionary<int, Dictionary<int, int>> byTeam)
        {
            var sb = new System.Text.StringBuilder();
            foreach (KeyValuePair<int, Dictionary<int, int>> team in byTeam)
                foreach (KeyValuePair<int, int> claim in team.Value)
                    sb.Append(sb.Length > 0 ? ";" : "").Append(team.Key).Append(':').Append(claim.Key).Append('=').Append(claim.Value);
            return sb.Length == 0 ? "-" : sb.ToString();
        }

        internal static Dictionary<int, Dictionary<int, int>> ParseClaims(string text)
        {
            var result = new Dictionary<int, Dictionary<int, int>>();
            if (string.IsNullOrEmpty(text) || text == "-") return result;
            foreach (string part in text.Split(';'))
            {
                int colon = part.IndexOf(':'), eq = part.IndexOf('=');
                if (colon < 0 || eq < colon) continue;
                int team = int.Parse(part.Substring(0, colon)), id = int.Parse(part.Substring(colon + 1, eq - colon - 1));
                if (!result.TryGetValue(team, out Dictionary<int, int> claims)) result[team] = claims = new Dictionary<int, int>();
                claims[id] = int.Parse(part.Substring(eq + 1));
            }
            return result;
        }

        // ---- diagnostics (no behavior change) ---------------------------------
        // When Tracing is on, every fighter records WHY its pick was made (Why)
        // and which rules were evaluated and rejected for it (Rejects).
        internal static bool Tracing;

        private static void SetWhy(Fighter f, string text)
        {
            if (Tracing) f.Why = text;
        }

        private static void Reject(Fighter f, string text)
        {
            if (!Tracing) return;
            if (f.Rejects == null) f.Rejects = new List<string>(8);
            if (f.Rejects.Count < 8) f.Rejects.Add(text);
        }

        private static void RejectGroup(Fighter[] members, string text)
        {
            if (!Tracing) return;
            foreach (Fighter m in members) Reject(m, text);
        }

        private static string Ids(Fighter[] members)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < members.Length; i++) sb.Append(i > 0 ? "," : "").Append(members[i].Id);
            return sb.ToString();
        }

        internal static List<JointPlan> PlanJoint(Fighter[] all, Dictionary<int, Dictionary<int, int>> externalByTeam,
            SwapMemory swaps, float now)
        {
            var index = new Dictionary<int, int>();
            for (int i = 0; i < all.Length; i++)
            {
                all[i].JointPick = -2;
                all[i].Why = null;
                all[i].Rejects = null;
                index[all[i].Id] = i;
            }

            // A local exchange is built around one engaged fighter A that could
            // take a new enemy Y: A's current enemy X, Y, every teammate contesting
            // X or Y (a swap partner or a 2v1 partner), and one step of their
            // enemies. Only small groups are solved, so a 2v2 inside a 20v20 is
            // its own candidate and the rest of the scrum does not matter.
            var candidates = new List<JointPlan>();
            var seen = new HashSet<string>();
            var committed = new HashSet<int>();
            MutualPairs(all, index, candidates, committed, swaps, now);
            CleanPairExchanges(all, index, externalByTeam, swaps, now, candidates, committed);
            for (int a = 0; a < all.Length; a++)
            {
                Fighter fa = all[a];
                if (fa.Current < 0) continue;
                foreach (Candidate y in fa.Options ?? System.Array.Empty<Candidate>())
                {
                    if (y.Id == fa.Current || !LocalRelief(y)) continue;
                    var group = new List<int> { a };
                    AddIndex(group, index, fa.Current);
                    AddIndex(group, index, y.Id);
                    for (int t = 0; t < all.Length; t++)
                    {
                        bool contested = all[t].Team == fa.Team && t != a && !group.Contains(t)
                            && ((fa.Current >= 0 && all[t].Current == fa.Current) || all[t].Current == y.Id);
                        if (contested) group.Add(t);
                    }
                    int size = group.Count;
                    for (int g = 0; g < size; g++) AddIndex(group, index, all[group[g]].Current);
                    if (group.Count < 2 || group.Count > MaxJointMembers) continue;

                    group.Sort((x, z) => all[x].Id.CompareTo(all[z].Id));
                    if (!seen.Add(string.Join(",", group.ConvertAll(g => all[g].Id)))) continue;
                    JointPlan plan = SolveJoint(all, group, externalByTeam, swaps, now);
                    if (plan != null) candidates.Add(plan);
                }
            }

            // Highest approach saving first; a fighter belongs to at most one
            // accepted exchange, so overlapping candidates are dropped.
            candidates.Sort((p, q) => p.Saving != q.Saving ? q.Saving.CompareTo(p.Saving)
                : p.AllIds[0].CompareTo(q.AllIds[0]));
            var taken = new HashSet<int>(committed);
            var result = new List<JointPlan>();
            // Mutual pairs and clean 2v2 plans are already committed: apply them.
            foreach (JointPlan clean in candidates.FindAll(c => c.Saving >= CleanExchangeMark))
            {
                for (int m = 0; m < clean.AllIds.Length; m++)
                {
                    all[index[clean.AllIds[m]]].JointPick = clean.AllTargets[m];
                    swaps?.MarkExchanged(clean.AllIds[m], now);
                }
                result.Add(clean);
            }
            candidates.RemoveAll(c => c.Saving >= CleanExchangeMark);
            foreach (JointPlan plan in candidates)
            {
                bool overlaps = false;
                foreach (int id in plan.AllIds)
                    if (taken.Contains(id)) { overlaps = true; break; }
                if (overlaps) continue;
                for (int m = 0; m < plan.AllIds.Length; m++)
                {
                    taken.Add(plan.AllIds[m]);
                    all[index[plan.AllIds[m]]].JointPick = plan.AllTargets[m];
                }
                for (int m = 0; m < plan.Ids.Length; m++) swaps?.MarkExchanged(plan.Ids[m], now);
                if (Tracing)
                    foreach (int id in plan.AllIds)
                        SetWhy(all[index[id]], $"joint:group(saving={plan.Saving:F2},members={string.Join(",", plan.AllIds)})");
                result.Add(plan);
            }
            return result;
        }

        private const float CleanExchangeMark = 100f;
        private const float MutualPairMark = 200f;

        // Pair every fighter with an enemy that is attacking it, both sides in
        // one decision. This is what makes "target the enemy who targets me"
        // stable: a one-sided switch cannot hold because the attacker is managed
        // too and would leave.
        private static void MutualPairs(Fighter[] all, Dictionary<int, int> index, List<JointPlan> result,
            HashSet<int> committed, SwapMemory swaps, float now)
        {
            var edges = new List<(float cost, Fighter a, Fighter b)>();
            foreach (Fighter a in all)
            {
                Candidate[] aOpts = a.Options ?? System.Array.Empty<Candidate>();
                bool hasAttacker = false;
                if (Tracing)
                    foreach (Candidate probe in aOpts)
                        if (probe.Incoming && probe.Distance <= MutualPairMeters) { hasAttacker = true; break; }

                if (a.PendingWrite) { if (hasAttacker) Reject(a, $"mp:self-pending-write({a.HeldReason})"); continue; }
                if (HoldActive(a)) { if (hasAttacker) Reject(a, $"mp:self-hold-active(age={a.HoldAge:F2})"); continue; }
                if (a.CurrentIncoming) continue;
                if (a.CurrentBlocked) { if (hasAttacker) Reject(a, "mp:self-blocked"); continue; }
                if (a.Current >= 0 && TryOption(aOpts, a.Current, out Candidate cur) && Threat(cur) != 0)
                {
                    if (hasAttacker) Reject(a, "mp:self-current-threat");
                    continue;
                }
                foreach (Candidate c in aOpts)
                {
                    if (!c.Incoming || c.Distance > MutualPairMeters) continue;
                    if (!index.TryGetValue(c.Id, out int bi)) { if (Tracing) Reject(a, $"mp:attacker-not-in-roster(#{c.Id})"); continue; }
                    Fighter b = all[bi];
                    if (b.Team == a.Team) continue;
                    if (b.PendingWrite) { if (Tracing) Reject(a, $"mp:attacker-pending-write(#{b.Id},{b.HeldReason})"); continue; }
                    if (HoldActive(b)) { if (Tracing) Reject(a, $"mp:attacker-hold-active(#{b.Id},age={b.HoldAge:F2})"); continue; }
                    if (committed.Contains(b.Id)) { if (Tracing) Reject(a, $"mp:attacker-taken(#{b.Id})"); continue; }
                    if (!TryOption(b.Options ?? System.Array.Empty<Candidate>(), a.Id, out Candidate back))
                    {
                        if (Tracing) Reject(a, $"mp:no-back-option(#{b.Id})");
                        continue;
                    }
                    if (back.Distance > MutualPairMeters) { if (Tracing) Reject(a, $"mp:back-too-far(#{b.Id},d={back.Distance:F1})"); continue; }
                    edges.Add((c.Distance + back.Distance, a, b));
                }
            }
            edges.Sort((x, y) => x.cost != y.cost ? x.cost.CompareTo(y.cost)
                : x.a.Id != y.a.Id ? x.a.Id.CompareTo(y.a.Id) : x.b.Id.CompareTo(y.b.Id));
            foreach (var e in edges)
            {
                if (committed.Contains(e.a.Id) || committed.Contains(e.b.Id))
                {
                    if (Tracing) Reject(e.a, $"mp:other-pair-won(attacker=#{e.b.Id})");
                    continue;
                }
                if (swaps != null && swaps.Cooling(e.a.Id, e.b.Id, now))
                {
                    if (Tracing) Reject(e.a, $"mp:cooling(#{e.b.Id})");
                    continue;
                }
                result.Add(new JointPlan
                {
                    Ids = new[] { e.a.Id, e.b.Id },
                    Targets = new[] { e.b.Id, e.a.Id },
                    AllIds = new[] { e.a.Id, e.b.Id },
                    AllTargets = new[] { e.b.Id, e.a.Id },
                    Saving = MutualPairMark - e.cost
                });
                committed.Add(e.a.Id);
                committed.Add(e.b.Id);
                if (Tracing)
                {
                    SetWhy(e.a, $"joint:mutual-pair(partner=#{e.b.Id},dist={e.cost:F1})");
                    SetWhy(e.b, $"joint:mutual-pair(partner=#{e.a.Id},dist={e.cost:F1})");
                }
            }
        }
        // A clean 2v2 only needs a small gain: the alternative is a crossing.
        private const float ExchangeMinSaving = 0.25f;
        // A swap is worth doing on geometry alone when the two fighters together
        // walk at least this much less, and neither loses more than the tolerance.
        private const float DistanceSwapMeters = 1f;
        // Removing a route through/beside a fighting pair may reach a little
        // further and cost a little more walk than an ordinary swap: the diagonal
        // is the thing being bought off.
        private const float CrossSwapReliefMeters = 5f;
        private const float CrossSwapReliefPathMeters = 6.5f;
        private const float CrossSwapTolerance = 1.5f;
        private const float DistanceSwapTolerance = 0.75f;

        // A clean 2v2 across both teams: two teammates each hold a different
        // enemy and each of those enemies is attacking the other teammate. All
        // four are planned together, so the writer either moves all four or
        // none. This is the one case that must never become a half switch.
        private static void CleanPairExchanges(Fighter[] all, Dictionary<int, int> index,
            Dictionary<int, Dictionary<int, int>> externalByTeam, SwapMemory swaps, float now,
            List<JointPlan> result, HashSet<int> committed)
        {
            for (int i = 0; i < all.Length; i++)
            {
                Fighter a = all[i];
                if (committed.Contains(a.Id) || a.PendingWrite || HoldActive(a) || a.Current < 0
                    || !a.CurrentInMeleeFront) continue;
                Candidate[] aOpts = a.Options ?? System.Array.Empty<Candidate>();
                if (!TryOption(aOpts, a.Current, out Candidate ownA)) continue;
                for (int j = i + 1; j < all.Length; j++)
                {
                    Fighter b = all[j];
                    if (b.Team != a.Team || committed.Contains(b.Id) || b.PendingWrite || HoldActive(b)
                        || b.Current < 0 || b.Current == a.Current || !b.CurrentInMeleeFront) continue;
                    Candidate[] bOpts = b.Options ?? System.Array.Empty<Candidate>();
                    if (!TryOption(bOpts, b.Current, out Candidate ownB)) continue;
                    // When the current routes cross a fighting pair, the swapped
                    // lanes may reach further: removing the diagonal is the goal.
                    bool crossingNow = ownA.Crossing > 0 || ownB.Crossing > 0;
                    float swapRelief = crossingNow ? CrossSwapReliefMeters : ReliefMeters;
                    float swapPathRelief = crossingNow ? CrossSwapReliefPathMeters : ReliefPathMeters;
                    if (!TryOption(aOpts, b.Current, out Candidate takeB)
                        || EffectiveDistance(takeB) > swapRelief || takeB.PathDistance > swapPathRelief) continue;
                    if (!TryOption(bOpts, a.Current, out Candidate takeA)
                        || EffectiveDistance(takeA) > swapRelief || takeA.PathDistance > swapPathRelief) continue;
                    if (!index.TryGetValue(a.Current, out int xi) || !index.TryGetValue(b.Current, out int yi)) continue;
                    Fighter x = all[xi], y = all[yi];
                    if (x.PendingWrite || y.PendingWrite || HoldActive(x) || HoldActive(y)) continue;
                    // Both enemies must already be fighting one of this pair, so the
                    // swap stays local; a fighter engaged elsewhere is never dragged in.
                    bool xInFight = x.Current == a.Id || x.Current == b.Id;
                    bool yInFight = y.Current == a.Id || y.Current == b.Id;
                    // A targetless enemy is free and may be taken; one engaged
                    // elsewhere must never be dragged in.
                    if (!(xInFight || x.Current < 0) || !(yInFight || y.Current < 0)) continue;
                    if (!TryOption(x.Options ?? System.Array.Empty<Candidate>(), b.Id, out Candidate xTake) || !LocalRelief(xTake)) continue;
                    if (!TryOption(y.Options ?? System.Array.Empty<Candidate>(), a.Id, out Candidate yTake) || !LocalRelief(yTake)) continue;
                    if (swaps != null && (swaps.Cooling(a.Id, b.Id, now)
                        || swaps.ExchangeLocked(a.Id, now) || swaps.ExchangeLocked(b.Id, now)
                        || swaps.ExchangeLocked(x.Id, now) || swaps.ExchangeLocked(y.Id, now))) continue;
                    float saving = ApproachCost(a, ownA) - ApproachCost(a, takeB)
                        + ApproachCost(b, ownB) - ApproachCost(b, takeA);
                    float metersGained = (ownA.Distance + ownB.Distance) - (takeB.Distance + takeA.Distance);
                    // The crossing removal is already priced into the saving through
                    // the crossing penalty in ApproachCost. Accepting a swap purely
                    // because the crossing count dropped -- regardless of real cost --
                    // accepted ZERO-value swaps in tight contact blobs, where there
                    // are no lanes left to uncross (the fighters have arrived; a 1-2 m
                    // "route" is noise). The write then never landed, positions never
                    // changed, and the same plan refired every time the 4 s exchange
                    // lock expired (ai139: clean-2v2 ping-pong, saving exactly 100.00
                    // every time). A swap must now genuinely pay: positive approach
                    // saving (crossing removal included) or a real distance gain.
                    int crossingGain = (ownA.Crossing + ownB.Crossing) - (takeB.Crossing + takeA.Crossing);
                    bool byDistance = metersGained >= DistanceSwapMeters
                        && ownA.Distance - takeB.Distance >= -DistanceSwapTolerance
                        && ownB.Distance - takeA.Distance >= -DistanceSwapTolerance;
                    if (saving < ExchangeMinSaving && !byDistance)
                    {
                        if (Tracing) Reject(a, $"ce:not-worthwhile(saving={saving:F2}<{ExchangeMinSaving:F2},meters={metersGained:F2},xing={crossingGain},with=#{b.Id})");
                        continue;
                    }
                    result.Add(new JointPlan
                    {
                        Ids = new[] { a.Id, b.Id, x.Id, y.Id },
                        Targets = new[] { b.Current, a.Current, b.Id, a.Id },
                        AllIds = new[] { a.Id, b.Id, x.Id, y.Id },
                        AllTargets = new[] { b.Current, a.Current, b.Id, a.Id },
                        // The clean mark keeps the plan in the committed class:
                        // 100 + anything positive stays above it, so the plan is
                        // never re-judged as a general group (and dropped).
                        Saving = CleanExchangeMark + System.Math.Max(0f, byDistance ? 10f + metersGained : saving)
                    });
                    committed.Add(a.Id);
                    committed.Add(b.Id);
                    committed.Add(x.Id);
                    committed.Add(y.Id);
                    if (Tracing)
                    {
                        string group = $"joint:clean-2v2(group={a.Id},{b.Id},{x.Id},{y.Id},saving={saving:F2},meters={metersGained:F2})";
                        SetWhy(a, group); SetWhy(b, group); SetWhy(x, group); SetWhy(y, group);
                    }
                    // The lock is recorded when the group is actually written
                    // (publisher), not when it is merely planned.
                    break;
                }
            }
        }

        private static void AddIndex(List<int> group, Dictionary<int, int> index, int id)
        {
            if (id < 0 || !index.TryGetValue(id, out int i) || group.Contains(i)) return;
            group.Add(i);
        }

        private static JointPlan SolveJoint(Fighter[] all, List<int> group, Dictionary<int, Dictionary<int, int>> externalByTeam,
            SwapMemory swaps, float now)
        {
            int k = group.Count;
            var members = new Fighter[k];
            var inGroup = new HashSet<int>();
            for (int m = 0; m < k; m++)
            {
                members[m] = all[group[m]];
                inGroup.Add(members[m].Id);
            }

            // Targets held by fighters outside the group, or by external claims,
            // are off limits for moves: the group must not pile onto them.
            var outside = new Dictionary<int, Dictionary<int, int>>();
            for (int i = 0; i < all.Length; i++)
            {
                if (inGroup.Contains(all[i].Id) || all[i].Current < 0) continue;
                if (!outside.TryGetValue(all[i].Team, out Dictionary<int, int> claims))
                    outside[all[i].Team] = claims = new Dictionary<int, int>();
                AddClaim(claims, all[i].Current, +1);
            }

            var cands = new Candidate[k][];
            var identity = new Candidate[k];
            var hasIdentity = new bool[k];
            bool identityFeasible = true;
            var fixedNow = new bool[k];
            for (int m = 0; m < k; m++)
            {
                Fighter f = members[m];
                Dictionary<int, int> blocked = new Dictionary<int, int>();
                if (externalByTeam.TryGetValue(f.Team, out Dictionary<int, int> external))
                    foreach (KeyValuePair<int, int> claim in external) blocked[claim.Key] = claim.Value;
                if (outside.TryGetValue(f.Team, out Dictionary<int, int> others))
                    foreach (KeyValuePair<int, int> claim in others) AddClaim(blocked, claim.Key, claim.Value);
                bool haveIdentity = TryOption(f.Options ?? System.Array.Empty<Candidate>(), f.Current, out identity[m]);
                hasIdentity[m] = haveIdentity;
                if (!haveIdentity) identityFeasible = false;
                // A fighter whose current opponent is outside this group is in
                // another fight; moving it would drag an outsider in. Treat it as
                // fixed so only fighters already inside the fight are rearranged.
                bool engagedOutside = f.Current >= 0 && !inGroup.Contains(f.Current);
                fixedNow[m] = f.PendingWrite || HoldActive(f) || engagedOutside
                    || InMeleeContact(f, f.Options ?? System.Array.Empty<Candidate>());
                if (engagedOutside) Reject(f, $"jt:engaged-outside(#{f.Current},group={Ids(members)})");

                var list = new List<Candidate>();
                if (fixedNow[m])
                {
                    if (haveIdentity) list.Add(identity[m]);
                }
                else
                {
                    var sorted = new List<Candidate>(f.Options ?? System.Array.Empty<Candidate>());
                    sorted.Sort((x, y) => JointCost(f, x).CompareTo(JointCost(f, y)));
                    foreach (Candidate c in sorted)
                    {
                        if (list.Count >= JointOptionsPerMember && !(haveIdentity && c.Id == f.Current)) continue;
                        bool identityOption = haveIdentity && c.Id == f.Current;
                        if (!identityOption)
                        {
                            if (Claims(blocked, c.Id) != 0 || !LocalRelief(c)) continue;
                            if (Threat(c) == 0 && c.Front < -0.35f) continue;
                        }
                        list.Add(c);
                    }
                    if (haveIdentity && !list.Exists(c => c.Id == f.Current)) list.Add(identity[m]);
                }
                if (list.Count == 0) return null;
                cands[m] = list.ToArray();
            }

            // Keeping every current target is a valid baseline only if the
            // targets are distinct; a standing 2v1 inside the group is not.
            // A double-up is priced, not forbidden: breaking it is worth up to
            // DoubleUpPenalty of approach cost, so a far free enemy is not chased.
            float identityCost = 0f;
            var identityTargets = new HashSet<int>();
            bool allHaveIdentity = true;
            for (int m = 0; m < k; m++)
            {
                if (!hasIdentity[m]) { allHaveIdentity = false; identityFeasible = false; continue; }
                identityCost += JointCost(members[m], identity[m]);
                if (!identityTargets.Add(members[m].Current)) { identityCost += DoubleUpPenalty; identityFeasible = false; }
            }

            var chosen = new Candidate[k];
            var used = new HashSet<int>();
            Candidate[] best = null;
            float bestCost = float.MaxValue;
            void Search(int m, float sum)
            {
                if (sum >= bestCost) return;
                if (m == k)
                {
                    bestCost = sum;
                    best = (Candidate[])chosen.Clone();
                    return;
                }
                foreach (Candidate c in cands[m])
                {
                    if (!used.Add(c.Id)) continue;
                    chosen[m] = c;
                    Search(m + 1, sum + JointCost(members[m], c));
                    used.Remove(c.Id);
                }
            }
            Search(0, 0f);
            if (best == null) { if (Tracing) RejectGroup(members, $"jt:no-distinct-assignment(group={Ids(members)})"); return null; }
            // Baseline: keeping the current targets when they are all still
            // eligible, otherwise each member's cheapest eligible option. A
            // group is never given a free pass just because one member's
            // current enemy left its window.
            float baseline = identityCost;
            if (!allHaveIdentity)
            {
                baseline = 0f;
                for (int m = 0; m < k; m++)
                {
                    if (hasIdentity[m]) { baseline += JointCost(members[m], identity[m]); continue; }
                    float cheapest = float.MaxValue;
                    foreach (Candidate c in cands[m]) cheapest = System.Math.Min(cheapest, JointCost(members[m], c));
                    baseline += cheapest;
                }
            }
            if (baseline - bestCost < JointMinSaving) { if (Tracing) RejectGroup(members, $"jt:saving-too-small({baseline - bestCost:F2}<{JointMinSaving:F2},group={Ids(members)})"); return null; }

            var moved = new List<int>();
            for (int m = 0; m < k; m++)
                if (best[m].Id != members[m].Current) moved.Add(m);
            if (moved.Count == 0) return null;

            // No unilateral self-defence inside a joint plan: moving onto an
            // enemy that is attacking me is only allowed if that enemy also
            // moves onto me in the same plan.
            for (int m = 0; m < k; m++)
            {
                if (best[m].Id == members[m].Current || !best[m].Incoming) continue;
                int partner = -1;
                for (int n = 0; n < k; n++) if (members[n].Id == best[m].Id) partner = n;
                if (partner < 0 || best[partner].Id != members[m].Id) { if (Tracing) RejectGroup(members, $"jt:unilateral-defence(#{members[m].Id}->#{best[m].Id},group={Ids(members)})"); return null; }
            }

            // Both sides of an exchange must come out about even. A team total can
            // hide one fighter taking a much longer approach, which is chasing.
            // A 2v1 break is exempt: its mover is leaving a shared target on purpose.
            for (int m = 0; m < k && identityFeasible; m++)
            {
                if (!hasIdentity[m] || best[m].Id == members[m].Current) continue;
                if (JointCost(members[m], identity[m]) - JointCost(members[m], best[m]) < -JointFairnessTolerance) { if (Tracing) RejectGroup(members, $"jt:unfair(#{members[m].Id},group={Ids(members)})"); return null; }
            }
            for (int m = 0; m < k; m++)
            {
                Fighter f = members[m];
                if (best[m].Id == f.Current) continue;
                bool leaving = f.CurrentInMeleeFront || CurrentThreat(f, f.Options ?? System.Array.Empty<Candidate>());
                if (!leaving) continue;
                int enemy = -1;
                for (int n = 0; n < k; n++)
                    if (members[n].Id == f.Current) enemy = n;
                if (enemy < 0 || best[enemy].Id == members[enemy].Current) { if (Tracing) RejectGroup(members, $"jt:attacker-stays(#{f.Id} leaves #{f.Current},group={Ids(members)})"); return null; }
            }
            for (int a = 0; a < moved.Count; a++)
            {
                if (swaps != null && swaps.ExchangeLocked(members[moved[a]].Id, now)) { if (Tracing) RejectGroup(members, $"jt:exchange-locked(#{members[moved[a]].Id},group={Ids(members)})"); return null; }
                for (int b = a + 1; b < moved.Count; b++)
                    if (swaps != null && swaps.Cooling(members[moved[a]].Id, members[moved[b]].Id, now)) { if (Tracing) RejectGroup(members, $"jt:cooling(group={Ids(members)})"); return null; }
            }

            var plan = new JointPlan
            {
                Ids = new int[moved.Count],
                Targets = new int[moved.Count],
                AllIds = new int[k],
                AllTargets = new int[k],
                Saving = baseline - bestCost
            };
            for (int m = 0; m < k; m++)
            {
                plan.AllIds[m] = members[m].Id;
                plan.AllTargets[m] = best[m].Id;
            }
            for (int i = 0; i < moved.Count; i++)
            {
                plan.Ids[i] = members[moved[i]].Id;
                plan.Targets[i] = best[moved[i]].Id;
            }
            return plan;
        }

        internal static int[] Plan(Fighter[] fighters, Dictionary<int, int> externalClaims)
            => Plan(fighters, externalClaims, null, 0f);

        internal static int[] Plan(Fighter[] fighters, Dictionary<int, int> externalClaims,
            SwapMemory swaps, float now, bool recordSwaps = true, Dictionary<int, float> approachSavings = null)
        {
            int[] picks = new int[fighters.Length];
            Candidate[][] options = new Candidate[fighters.Length][];
            for (int i = 0; i < fighters.Length; i++)
                options[i] = SortedCopy(fighters[i].Options);

            var fixedPick = new bool[fighters.Length];
            string[] why = Tracing ? new string[fighters.Length] : null;
            for (int i = 0; i < fighters.Length; i++)
            {
                Fighter fighter = fighters[i];
                // A hold is only broken by a real close danger: someone stabbing
                // this fighter from behind inside knife range, or an enemy that
                // is attacking them and standing behind them at that range.
                // The rule is "focus on the enemy attacking me when it is fairly
                // close", so an incoming attacker inside 2.5 m breaks the write
                // hold; a hit or a rear attacker inside 1.6 m does too.
                // The 4 m self-defence window applies when the fighter is free to
                // switch. A write hold is only broken by real close danger, or the
                // scrum would flip every tick.
                bool exposed = !CurrentThreat(fighter, options[i]) && System.Array.Exists(options[i],
                    c => c.Distance <= 1.6f
                        && (Threat(c) == 2 || (c.Incoming && c.Front < -0.5f)));
                // Attack-stage fighters cannot switch mid-swing; write-held
                // fighters keep the target they were just sent to. Both are
                // fixed before matching so nobody else is steered onto it.
                if (fighter.JointPick >= 0)
                {
                    picks[i] = fighter.JointPick;
                    fixedPick[i] = true;
                    if (why != null) why[i] = fighter.Why ?? "joint:unspecified";
                }
                else if (fighter.CurrentIncoming && fighter.Current >= 0)
                {
                    // Already in a mutual engagement: keep it unless a structural
                    // pass (exchange / pile) explicitly moves this fighter.
                    picks[i] = fighter.Current;
                    fixedPick[i] = true;
                    if (why != null) why[i] = $"keep:mutual-engagement(with=#{fighter.Current})";
                }
                else if (fighter.Held || (HoldActive(fighter) && !exposed))
                {
                    picks[i] = fighter.Current;
                    fixedPick[i] = true;
                    if (why != null)
                        why[i] = fighter.Held ? $"held:{fighter.HeldReason ?? "unknown"}"
                            : $"hold:write-hold(age={fighter.HoldAge:F2},exposed={(exposed ? 1 : 0)})";
                }
                else if (!exposed && InMeleeContact(fighter, options[i]))
                {
                    // Melee-contact stickiness. Inside contact range the value of
                    // hitting one enemy or the other is the same, while every
                    // switch costs a turn, a walk and an opening -- so the target
                    // is kept, and only the structural passes below (anti-pile
                    // peel, which ignores fixedPick) may still move this fighter.
                    // Mutual self-defence was already decided in PlanJoint.
                    picks[i] = fighter.Current;
                    fixedPick[i] = true;
                    if (why != null) why[i] = $"keep:melee-contact(with=#{fighter.Current})";
                }
            }
            AssignUnique(fighters, options, picks, fixedPick, externalClaims, why);

            var planned = new Dictionary<int, int>(externalClaims);
            for (int i = 0; i < fighters.Length; i++)
                AddClaim(planned, picks[i], +1);

            var actual = new Dictionary<int, int>(externalClaims);
            for (int i = 0; i < fighters.Length; i++)
                AddClaim(actual, fighters[i].Current, +1);
            var ownerByCurrent = new Dictionary<int, int>();
            for (int i = 0; i < fighters.Length; i++)
                if (fighters[i].Current >= 0 && Claims(actual, fighters[i].Current) == 1)
                    ownerByCurrent[fighters[i].Current] = i;

            bool[] coordinated = new bool[fighters.Length];
            bool[] exchanged = new bool[fighters.Length];
            // Self-defence comes only from mutual pairing (MutualPairs), never
            // from a per-fighter fallback.
            var defendPick = new bool[fighters.Length];
            for (int i = 0; i < fighters.Length; i++)
                if (fixedPick[i] && fighters[i].JointPick >= 0) exchanged[i] = true;

            // Compare actual pairings without the incumbent score bonus or
            // the incoming preference. Pick the greatest approach saving first
            // when several exchanges compete for the same fighter.
            var trades = new List<(float saving, int first, int second)>();
            for (int i = 0; i < fighters.Length; i++)
            {
                Fighter f = fighters[i];
                int current = f.Current;
                // A fighter in a mutual fight (its target attacks it back) is never
                // traded away: that is how two mutual pairs became a four-cycle.
                if (f.CurrentIncoming && current >= 0)
                {
                    if (Tracing) Reject(f, "tr:mutual-engagement");
                    continue;
                }
                if (Locked(f) || fixedPick[i] || current < 0 || Claims(actual, current) != 1
                    || !TryOption(options[i], current, out Candidate old)) continue;
                float oldCost = ApproachCost(f, old);
                foreach (Candidate c in options[i])
                {
                    if (!ownerByCurrent.TryGetValue(c.Id, out int j) || j <= i) continue;
                    Fighter peer = fighters[j];
                    if (peer.CurrentIncoming) { if (Tracing) Reject(f, $"tr:peer-mutual-engagement(#{peer.Id})"); continue; }
                    if (Locked(peer) || fixedPick[j]) { if (Tracing) Reject(f, $"tr:peer-locked(#{peer.Id})"); continue; }
                    if (swaps != null && (swaps.Cooling(f.Id, peer.Id, now)
                        || swaps.ExchangeLocked(f.Id, now) || swaps.ExchangeLocked(peer.Id, now)))
                    {
                        if (Tracing) Reject(f, $"tr:cooling-or-locked(#{peer.Id})");
                        continue;
                    }
                    // Never trade INTO a crossing lane: the swap must not create
                    // the diagonal the clean-lane rule exists to prevent.
                    if (c.Crossing > 0 && old.Crossing == 0)
                    {
                        if (Tracing) Reject(f, $"tr:creates-crossing(to=#{c.Id})");
                        continue;
                    }
                    float gain = oldCost - ApproachCost(f, c);
                    if (!CanTrade(f, old, c, gain)) continue;
                    if (!TryOption(options[j], c.Id, out Candidate peerOld) || !TryOption(options[j], current, out Candidate peerNew)) continue;
                    float peerGain = ApproachCost(peer, peerOld) - ApproachCost(peer, peerNew);
                    if (!CanTrade(peer, peerOld, peerNew, peerGain)) continue;
                    float saving = gain + peerGain;
                    float threshold = HoldActive(f) || HoldActive(peer) ? 0.95f : 0.45f;
                    if (saving < threshold || System.Math.Max(gain, peerGain) < 0.28f)
                    {
                        if (Tracing) Reject(f, $"tr:gain-too-small(peer=#{peer.Id},saving={saving:F2}<{threshold:F2})");
                        continue;
                    }
                    trades.Add((saving, i, j));
                }
            }
            trades.Sort((a, b) => a.saving != b.saving ? b.saving.CompareTo(a.saving)
                : a.first != b.first ? a.first.CompareTo(b.first) : a.second.CompareTo(b.second));
            foreach (var trade in trades)
            {
                int i = trade.first, j = trade.second;
                int firstTarget = fighters[i].Current, secondTarget = fighters[j].Current;
                if (coordinated[i] || coordinated[j]
                    || ThirdPartyPlanned(planned, picks, i, j, firstTarget)
                    || ThirdPartyPlanned(planned, picks, i, j, secondTarget)) continue;
                SetPick(planned, picks, i, secondTarget);
                SetPick(planned, picks, j, firstTarget);
                if (why != null)
                {
                    why[i] = $"trade:approach(saving={trade.saving:F2},peer=#{fighters[j].Id})";
                    why[j] = $"trade:approach(saving={trade.saving:F2},peer=#{fighters[i].Id})";
                }
                coordinated[i] = coordinated[j] = exchanged[i] = exchanged[j] = true;
                if (approachSavings != null) approachSavings[fighters[i].Id] = approachSavings[fighters[j].Id] = trade.saving;
                if (recordSwaps)
                {
                    swaps?.Record(fighters[i].Id, fighters[j].Id, now);
                    swaps?.MarkExchanged(fighters[i].Id, now);
                    swaps?.MarkExchanged(fighters[j].Id, now);
                }
            }

            // An already active 2v1 must not evaporate because both attackers'
            // independent best choices point elsewhere. Keep exactly one on the
            // victim; prefer to release the fighter with a real incoming free peel.
            for (int i = 0; i < fighters.Length; i++)
            {
                Fighter first = fighters[i];
                int victim = first.Current;
                if (coordinated[i] || victim < 0 || Claims(actual, victim) != 2) continue;
                int j = -1;
                int internalCount = 0;
                for (int k = 0; k < fighters.Length; k++)
                    if (fighters[k].Current == victim)
                    {
                        internalCount++;
                        if (k != i) j = k;
                    }
                if (internalCount != 2 || j < 0 || j < i || coordinated[j] || defendPick[i] || defendPick[j]) continue;
                if (first.CurrentBlocked || fighters[j].CurrentBlocked) continue;
                if (Locked(first) && Locked(fighters[j])) continue;

                Candidate peelI = default, peelJ = default;
                bool hasI = !Locked(first) && TryFindActivePeel(options, planned, actual, picks, i, j, victim, out peelI);
                bool hasJ = !Locked(fighters[j]) && TryFindActivePeel(options, planned, actual, picks, j, i, victim, out peelJ);

                if (hasI || hasJ)
                {
                    bool peelFirst = !hasJ || (hasI && PreferPeel(first, fighters[j], options[i], options[j], peelI, peelJ));
                    SetPick(planned, picks, peelFirst ? j : i, victim);
                    SetPick(planned, picks, peelFirst ? i : j, peelFirst ? peelI.Id : peelJ.Id);
                    if (why != null)
                    {
                        int mover = peelFirst ? i : j, stayer = peelFirst ? j : i;
                        why[mover] = $"peel:2v1(victim=#{victim},to=#{picks[mover]})";
                        why[stayer] = $"peel:2v1-stays(victim=#{victim})";
                    }
                }
                else if (Claims(planned, victim) == 0)
                {
                    SetPick(planned, picks, first.Id < fighters[j].Id ? i : j, victim);
                }
            }

            int[] beforeVeto = why != null ? (int[])picks.Clone() : null;
            VetoMeleeJoins(fighters, actual, planned, picks, exchanged, defendPick);
            if (why != null)
                for (int i = 0; i < picks.Length; i++)
                    if (picks[i] != beforeVeto[i]) why[i] = $"veto:melee-join-restored(back-to=#{picks[i]})";
            // Check the final plan, including actual piles restored by the veto.
            // Works for 2v1, larger piles, and claims from outside this planner.
            while (true)
            {
                int peeler = -1;
                Candidate best = default;
                for (int i = 0; i < fighters.Length; i++)
                {
                    if (Locked(fighters[i]) || exchanged[i] || defendPick[i] || Claims(planned, picks[i]) < 2
                        || !TryFindActivePeel(options, planned, actual, picks, i, -1, picks[i], out Candidate c)) continue;
                    if (peeler >= 0 && !PreferPeel(fighters[i], fighters[peeler], options[i], options[peeler], c, best)) continue;
                    peeler = i;
                    best = c;
                }
                if (peeler < 0) break;
                if (why != null) why[peeler] = $"peel:pile(from=#{picks[peeler]},to=#{best.Id},d={best.Distance:F1})";
                SetPick(planned, picks, peeler, best.Id);
            }
            if (Tracing)
                for (int i = 0; i < fighters.Length; i++)
                    if (fighters[i].JointPick < 0)
                        fighters[i].Why = why[i] ?? (picks[i] < 0 ? "none:no-candidate" : "assign:unspecified");
            return picks;
        }

        private static int Priority(Fighter f, Candidate c, bool currentThreat, bool allowRelief)
        {
            int threat = c.Id != f.Current && !currentThreat ? Threat(c) : 0;
            // Close attackers override; a distant one is only a destination when
            // the fighter has no fight in hand (see the AssignUnique guard).
            if (threat != 0) return c.Distance <= IncomingMeters ? threat + 2 : 1;
            if (allowRelief && CanRelieveAlly(c)) return 2;
            return c.Id == f.OpeningPartner ? 1 : 0;
        }

        private static void AssignUnique(Fighter[] fighters, Candidate[][] options, int[] picks,
            bool[] fixedPick, Dictionary<int, int> externalClaims, string[] why = null)
        {
            int n = fighters.Length;
            var desire = new Dictionary<int, int>();
            for (int i = 0; i < n; i++)
            {
                if (fixedPick[i]) continue;
                for (int c = 0; c < options[i].Length; c++)
                    if (options[i][c].Id != fighters[i].Current)
                        desire[options[i][c].Id] = desire.TryGetValue(options[i][c].Id, out int d) ? d + 1 : 1;
            }

            var teammateIncumbent = new HashSet<int>();
            for (int i = 0; i < n; i++)
                if (fighters[i].Current >= 0) teammateIncumbent.Add(fighters[i].Current);

            var pairs = new List<(int priority, float grade, bool incumbent, int fi, int id)>();
            var alternatives = new List<int>[n];
            for (int i = 0; i < n; i++)
            {
                alternatives[i] = new List<int>();
                if (fixedPick[i]) continue;
                Fighter f = fighters[i];
                bool currentThreat = CurrentThreat(f, options[i]);
                bool haveCurrent = TryOption(options[i], f.Current, out Candidate old);
                // A clean lane is an eligible enemy whose route does not pass a
                // fighting pair. If the current approach is diagonal (or there is no
                // target yet) the clean lane wins outright: walking through another
                // fight is worse than a slightly longer but open approach.
                bool diagonalWalker = haveCurrent && old.Crossing > 0;
                float cleanRadius = diagonalWalker ? CrossSwapReliefMeters : ReliefMeters;
                float cleanPathRadius = diagonalWalker ? CrossSwapReliefPathMeters : ReliefPathMeters;
                Candidate clean = default;
                bool hasClean = false;
                foreach (Candidate option in options[i])
                {
                    if (option.Id == f.Current || option.Crossing != 0
                        || EffectiveDistance(option) > cleanRadius || option.PathDistance > cleanPathRadius) continue;
                    if (!hasClean || option.Grade > clean.Grade) { clean = option; hasClean = true; }
                }
                // Only a fighter already walking a diagonal route is redirected; a fighter
                // with no target keeps the normal priority order (help, threat).
                // A fighter already walking a diagonal is redirected to the clean
                // lane; a fighter with no target yet simply refuses crossing ones.
                bool needsCleanLane = hasClean && !currentThreat && (diagonalWalker || !haveCurrent);
                for (int c = 0; c < options[i].Length; c++)
                {
                    Candidate cand = options[i][c];
                    bool incumbent = cand.Id == f.Current;
                    bool help = !currentThreat && (!haveCurrent || !CanRelieveAlly(old))
                        && (!f.CurrentInMeleeFront || !haveCurrent || cand.Grade >= old.Grade * 0.8f);
                    // Back line: do not take a target that needs a flank run. A close
                    // enemy (a penetrator inside our ranks) is always fair game.
                    if (f.BackLine && !incumbent && cand.Flank && cand.Distance > 3f)
                    {
                        if (Tracing) Reject(f, $"assign:flank-vetoed(to=#{cand.Id},d={cand.Distance:F1})");
                        continue;
                    }
                    int priority = Priority(f, cand, currentThreat, help);
                // A clean incumbent must not be traded for a crossing lane either:

                // the switch exists to REMOVE diagonals, not to create them.

                if (hasClean && !currentThreat && !incumbent && cand.Crossing > 0 && old.Crossing <= 0)

                {

                    if (Tracing) Reject(f, $"assign:creates-crossing(to=#{cand.Id},xing={cand.Crossing})");

                    continue;

                }

                    if (needsCleanLane && !incumbent)
                    {
                        if (cand.Crossing > 0)
                        {
                            if (Tracing) Reject(f, $"assign:diagonal-vetoed(to=#{cand.Id},xing={cand.Crossing},clean=#{clean.Id})");
                            continue;
                        }
                        if (diagonalWalker && cand.Id != clean.Id)
                        {
                            if (Tracing) Reject(f, $"assign:diagonal-redirect(to=#{cand.Id},clean=#{clean.Id})");
                            continue;
                        }
                        if (diagonalWalker && cand.Id == clean.Id)
                            priority = System.Math.Max(priority, 2);
                    }
                    if (!incumbent && teammateIncumbent.Contains(cand.Id)) continue;
                    if (!incumbent && Claims(externalClaims, cand.Id) != 0) continue;
                    float margin = old.RecentHit && Threat(old) == 2 ? 1.65f : SwitchMargin;
                    if (!incumbent && priority < 2 && haveCurrent && cand.Grade < old.Grade * margin) continue;
                    if (!incumbent && priority < 2 && f.CurrentInMeleeFront && f.Current >= 0
                        && desire.TryGetValue(cand.Id, out int d) && d >= 2) continue;
                    pairs.Add((priority, cand.Grade, incumbent, i, cand.Id));
                }
            }
            pairs.Sort((x, y) =>
            {
                if (x.priority != y.priority) return y.priority.CompareTo(x.priority);
                if (x.grade != y.grade) return y.grade.CompareTo(x.grade);
                if (x.incumbent != y.incumbent) return y.incumbent.CompareTo(x.incumbent);
                if (x.fi != y.fi) return x.fi.CompareTo(y.fi);
                return x.id.CompareTo(y.id);
            });

            var owner = new Dictionary<int, int>();
            var protectedOwner = new HashSet<int>();
            foreach (int id in externalClaims.Keys) owner[id] = -1;
            for (int i = 0; i < n; i++)
            {
                if (!fixedPick[i]) picks[i] = -1;
                else if (picks[i] >= 0) owner[picks[i]] = -1;
            }
            foreach (var pair in pairs)
            {
                alternatives[pair.fi].Add(pair.id);
                if (picks[pair.fi] >= 0 || owner.ContainsKey(pair.id)) continue;
                picks[pair.fi] = pair.id;
                owner.Add(pair.id, pair.fi);
                if (why != null)
                    why[pair.fi] = pair.incumbent ? $"assign:incumbent(grade={pair.grade:F2})"
                        : $"assign:priority={pair.priority}(grade={pair.grade:F2},to=#{pair.id})";
                // A self-defence pick is not traded away to open a route for a
                // teammate: the enemy is attacking this fighter.
                if (pair.priority >= 3) protectedOwner.Add(pair.fi);
            }

            // A first choice can block a teammate's only free route. Try to
            // move the first picker to another eligible option before sharing.
            int[] beforeCover = why != null ? (int[])picks.Clone() : null;
            for (int i = 0; i < n; i++)
                if (!fixedPick[i] && picks[i] < 0)
                    TryCover(i, alternatives, picks, owner, protectedOwner, new HashSet<int>());
            if (why != null)
                for (int i = 0; i < n; i++)
                    if (!fixedPick[i] && picks[i] != beforeCover[i] && picks[i] >= 0)
                        why[i] = $"assign:repair-reroute(to=#{picks[i]})";

            var load = new Dictionary<int, int>(externalClaims);
            foreach (int pick in picks) AddClaim(load, pick, 1);
            for (int i = 0; i < n; i++)
            {
                if (fixedPick[i] || picks[i] >= 0) continue;
                Fighter f = fighters[i];
                if (f.Current >= 0 && !f.CurrentBlocked && (f.CurrentInMeleeFront || f.PendingNearby || options[i].Length == 0))
                {
                    picks[i] = f.Current;
                    AddClaim(load, picks[i], 1);
                    if (why != null)
                        why[i] = $"assign:keep-current(inFront={(f.CurrentInMeleeFront ? 1 : 0)},pendingNearby={(f.PendingNearby ? 1 : 0)},opts={options[i].Length})";
                    continue;
                }
                if (f.PendingNearby) { if (why != null) why[i] = "none:pending-nearby-unchecked"; continue; }
                int best = -1;
                int bestLoad = int.MaxValue, bestPriority = -1;
                bool currentThreat = CurrentThreat(f, options[i]);
                foreach (Candidate c in options[i])
                {
                    int count = Claims(load, c.Id);
                    int priority = Priority(f, c, currentThreat, allowRelief: count == 0 && !currentThreat);
                    // The incumbent outranks an equal-load alternative here: the
                    // fallback has no grade margin of its own, so without this a
                    // fighter the greedy could not place rotated through every
                    // nearby enemy as grades fluctuated (ai135 fallback-free
                    // ping-pong). A strictly freer enemy still wins on load.
                    if (c.Id == f.Current) priority += 1;
                    if (count < bestLoad || (count == bestLoad && priority > bestPriority))
                    {
                        best = c.Id;
                        bestLoad = count;
                        bestPriority = priority;
                    }
                }
                picks[i] = best;
                AddClaim(load, best, 1);
                if (why != null)
                    why[i] = bestLoad > 0 ? $"assign:fallback-share(to=#{best},load={bestLoad})"
                        : $"assign:fallback-free(to=#{best})";
            }
        }

        private static bool TryCover(int fighter, List<int>[] alternatives, int[] picks,
            Dictionary<int, int> owner, HashSet<int> protectedOwner, HashSet<int> visited)
        {
            foreach (int target in alternatives[fighter])
            {
                if (!visited.Add(target)) continue;
                if (owner.TryGetValue(target, out int previous)
                    && (previous < 0 || protectedOwner.Contains(previous)
                        || !TryCover(previous, alternatives, picks, owner, protectedOwner, visited))) continue;
                owner[target] = fighter;
                picks[fighter] = target;
                return true;
            }
            return false;
        }

        private static void VetoMeleeJoins(Fighter[] fighters, Dictionary<int, int> actual,
            Dictionary<int, int> planned, int[] picks, bool[] exchanged, bool[] defendPick)
        {
            // Evaluate a whole pass before restoring incumbents so simultaneous joins
            // cannot be decided by fighter iteration order. Restored claims can veto
            // further switches, but a veto never gets undone in this plan.
            var vetoes = new List<int>();
            do
            {
                vetoes.Clear();
                for (int i = 0; i < fighters.Length; i++)
                {
                    Fighter f = fighters[i];
                    int pick = picks[i];
                    if (exchanged[i] || defendPick[i] || !f.CurrentInMeleeFront || f.Current < 0
                        || pick < 0 || pick == f.Current) continue;
                    if (Claims(actual, pick) > 0 || Claims(planned, pick) > 1)
                        vetoes.Add(i);
                }
                foreach (int i in vetoes)
                    SetPick(planned, picks, i, fighters[i].Current);
            } while (vetoes.Count != 0);
        }

        private static bool TryFindActivePeel(Candidate[][] options,
            Dictionary<int, int> planned, Dictionary<int, int> actual, int[] picks,
            int actorIndex, int peerIndex, int victim, out Candidate found)
        {
            found = default;
            bool anyValid = false;
            foreach (Candidate c in options[actorIndex])
            {
                if (c.Id == victim || !PeelRelief(c)
                    || Claims(actual, c.Id) != 0) continue;
                int thirdParty = Claims(planned, c.Id)
                    - (picks[actorIndex] == c.Id ? 1 : 0)
                    - (peerIndex >= 0 && picks[peerIndex] == c.Id ? 1 : 0);
                if (thirdParty != 0) continue;
                if (!anyValid || PeelPriority(c) > PeelPriority(found))
                {
                    anyValid = true;
                    found = c;
                }
            }
            return anyValid;
        }

        private static bool PreferPeel(Fighter a, Fighter b, Candidate[] aOptions, Candidate[] bOptions,
            Candidate first, Candidate second)
        {
            int aThreat = PeelPriority(first), bThreat = PeelPriority(second);
            bool aMutual = CurrentThreat(a, aOptions), bMutual = CurrentThreat(b, bOptions);
            if (aMutual != bMutual) return !aMutual;
            if (aThreat != bThreat) return aThreat > bThreat;
            if (first.Grade != second.Grade) return first.Grade > second.Grade;
            return a.Id > b.Id;
        }

        private static bool ThirdPartyPlanned(Dictionary<int, int> planned, int[] picks, int i, int j, int target)
        {
            int count = Claims(planned, target)
                - (picks[i] == target ? 1 : 0)
                - (picks[j] == target ? 1 : 0);
            return count != 0;
        }

        private static void SetPick(Dictionary<int, int> claims, int[] picks, int index, int target)
        {
            AddClaim(claims, picks[index], -1);
            picks[index] = target;
            AddClaim(claims, picks[index], +1);
        }

        internal static Candidate[] SortedCopy(Candidate[] source)
        {
            if (source == null || source.Length == 0) return new Candidate[0];
            Candidate[] copy = (Candidate[])source.Clone();
            for (int i = 1; i < copy.Length; i++)
            {
                Candidate value = copy[i];
                int j = i - 1;
                while (j >= 0 && (copy[j].Grade < value.Grade || (copy[j].Grade == value.Grade && copy[j].Id > value.Id)))
                {
                    copy[j + 1] = copy[j];
                    j--;
                }
                copy[j + 1] = value;
            }
            return copy;
        }

        internal static bool TryOption(Candidate[] options, int id, out Candidate found)
        {
            for (int i = 0; i < options.Length; i++)
                if (options[i].Id == id)
                {
                    found = options[i];
                    return true;
                }
            found = default;
            return false;
        }

        internal static int Claims(Dictionary<int, int> claims, int id)
            => id >= 0 && claims.TryGetValue(id, out int count) ? count : 0;

        internal static void AddClaim(Dictionary<int, int> claims, int id, int delta)
        {
            if (id < 0) return;
            int count = Claims(claims, id) + delta;
            if (count <= 0) claims.Remove(id);
            else claims[id] = count;
        }
    }
}
