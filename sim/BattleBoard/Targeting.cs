using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using CombatAI;
using Tactics = CombatAI.ManagedGroupTactics;
using F = CombatAI.ManagedChargeTargetPlanner.Fighter;
using C = CombatAI.ManagedChargeTargetPlanner.Candidate;

namespace BattleBoard
{
    // The real target system, driven the way ManagedChargeTargeting drives it
    // in the mod: per-pass snapshots -> per-team ManagedSuggestCommit.Commit ->
    // published commitments. Candidate construction mirrors BuildSnapshot
    // (grades, lead/projected distances, crossing, pressured-ally, lone,
    // flank); path distance comes from the whiteboard's obstacle-aware estimate
    // instead of the nav mesh. The exchange model provides action holds and
    // guard/attack inputs without simulating damage.
    internal sealed class Targeting
    {
        internal readonly Tactics.Frontline Frontline = new Tactics.Frontline();
        internal readonly ManagedGroupCoordination GroupOrders = new ManagedGroupCoordination();
        internal readonly Tactics.PlayerFocus PlayerFocus = new Tactics.PlayerFocus();
        public readonly List<Tactics.ContactSegment> ContactLines = new List<Tactics.ContactSegment>();
        public int PlayerFocusTarget => PlayerFocus.Target;
        public string LastPassSummary = "";
        public int Pass;

        // Production uses inferred player focus in the same intent map as AI commitments.
        private int TargetOf(Fighter fighter) => fighter.IsPlayer ? PlayerFocus.Target : fighter.Committed;

        private const float PassDt = 0.3f;
        private const float LeadSeconds = 0.5f;
        private float _lastPass = -99f;
        private float _lastPassAt = -1f;
        private readonly Dictionary<int, float> _pressuredFor = new Dictionary<int, float>();
        private readonly HashSet<int> _loneEnemies = new HashSet<int>();

        public void Reset()
        {
            Frontline.Clear();
            GroupOrders.Clear();
            PlayerFocus.Clear();
            _pressuredFor.Clear();
            _loneEnemies.Clear();
            _lastPass = -99f;
            _lastPassAt = -1f;
            Pass = 0;
            ManagedSuggestCommit.Reset();
        }

        // Cheap per-frame refresh so movement always reads fresh geometry.
        public void UpdateFrontline(World w)
        {
            var bodies = new List<Tactics.Body>(w.Agents.Count);
            foreach (Fighter a in w.Agents)
                if (a.Alive)
                    bodies.Add(new Tactics.Body(a.Id, a.Team, a.Pos.X, a.Pos.Y, a.Face.X, a.Face.Y));
            Frontline.Update(bodies, w.Now, (ta, tb) => ta != tb);
            // re-tag bodies with the group the perception assigned, so contact
            // lines are computed per group-versus-group confrontation
            var tagged = new List<Tactics.Body>(bodies.Count);
            foreach (Tactics.Body b in bodies)
            {
                bool hasFrame = Frontline.Frames.TryGetValue(b.Id, out var frame);
                int group = hasFrame ? frame.Core : -1;
                bool inFormation = !hasFrame || frame.InFormation;
                bool super = hasFrame && group >= 0 && Frontline.SuperGroups.Contains(group)
                    && Frontline.EffectiveOf.TryGetValue(b.Id, out int eff)
                    && Frontline.SuperEffectiveKey.TryGetValue(group, out int sk) && sk == eff;
                var fa = w.ById(b.Id);
                tagged.Add(new Tactics.Body(b.Id, b.Team, b.Position.X, b.Position.Y,
                    fa != null ? fa.Face.X : 0f, fa != null ? fa.Face.Y : 0f, group, inFormation, super));
            }
            ContactLines.Clear();
            foreach (Tactics.Clash clash in Tactics.Clashes(tagged, (ta, tb) => ta != tb, 3f,
                (a, b) => { var fa = w.ById(a); return fa != null && TargetOf(fa) == b; }))
            {
                Tactics.ContactSegment seg = Tactics.StraightBorder(clash.Midpoints);
                if (seg.Points != null) ContactLines.Add(seg);
            }
        }

        public void UpdatePlayerFocus(World w)
        {
            Fighter player = w.PlayerId >= 0 ? w.ById(w.PlayerId) : null;
            if (player == null || !player.Alive) { PlayerFocus.Clear(); return; }
            var enemies = new List<Tactics.Body>();
            foreach (Fighter e in w.Agents)
                if (e.Alive && e.Team != player.Team)
                    enemies.Add(new Tactics.Body(e.Id, e.Team, e.Pos.X, e.Pos.Y));
            var pos = new Tactics.Point(player.Pos.X, player.Pos.Y);
            var look = new Tactics.Point(player.Face.X, player.Face.Y);
            PlayerFocus.Update(pos, look, enemies, w.Now);
        }

        public void MaybeRunPass(World w)
        {
            if (w.Now - _lastPass < PassDt) return;
            _lastPass = w.Now;
            RunPass(w);
        }

        // User-driven experiment lever: wipe one agent's commitment (or all of
        // them) plus its planner memory, then force an immediate recompute so
        // the re-pick is visible in the very next frames.
        public void ClearCommitment(World w, int id)
        {
            Fighter f = w.ById(id);
            if (f == null || f.Committed < 0) return;
            int was = f.Committed;
            f.Committed = -1;
            ManagedSuggestCommit.Forget(id);
            _lastPass = -99f;
            SimLog.Write($"[CLEAR] t={w.Now:F2} #{id} cleared (was #{was})");
        }

        public void ClearAllCommitments(World w)
        {
            int n = 0;
            foreach (Fighter f in w.Agents)
            {
                if (!f.Alive || f.Committed < 0) continue;
                f.Committed = -1;
                ManagedSuggestCommit.Forget(f.Id);
                n++;
            }
            _lastPass = -99f;
            SimLog.Write($"[CLEAR] t={w.Now:F2} all commitments wiped ({n} agents)");
        }

        private void RunPass(World w)
        {
            Pass++;
            UpdateFrontline(w);
            UpdatePlayerFocus(w);
            var units = new List<ManagedGroupCoordination.Unit>(w.Agents.Count);
            foreach (Fighter a in w.Agents)
                if (a.Alive)
                    units.Add(new ManagedGroupCoordination.Unit(a.Id, a.Team, new Tactics.Point(a.Pos.X, a.Pos.Y),
                        Fighter.Reach, TargetOf(a), !a.IsPlayer, a.ShakenUntil > w.Now));
            GroupOrders.Update(units, Frontline, w.Now);

            // pressure[victim] = live attackers committed to victim and close
            var pressure = new Dictionary<int, int>();
            var closeMelee = new HashSet<int>();
            foreach (Fighter attacker in w.Agents)
            {
                if (!attacker.Alive || TargetOf(attacker) < 0) continue;
                Fighter victim = w.ById(TargetOf(attacker));
                if (victim == null || !victim.Alive || victim.Team == attacker.Team) continue;
                float d = (victim.Pos - attacker.Pos).Length();
                if (d > (attacker.IsPlayer ? 6f : ManagedChargeTargetPlanner.NearbyMeters)) continue;
                pressure[victim.Id] = pressure.TryGetValue(victim.Id, out int n) ? n + 1 : 1;
                closeMelee.Add(attacker.Id);
            }

            // sustained pressure (mirrors production's time-weighted help rule)
            float passDt = _lastPassAt < 0f ? 0f : Math.Max(0f, w.Now - _lastPassAt);
            _lastPassAt = w.Now;
            if (passDt > 0f)
            {
                var decay = new List<int>(_pressuredFor.Keys);
                foreach (int id in decay)
                {
                    if (pressure.TryGetValue(id, out int pc) && pc >= 2) continue;
                    float v = _pressuredFor[id] - passDt * 0.5f;
                    if (v <= 0f) _pressuredFor.Remove(id); else _pressuredFor[id] = v;
                }
                foreach (KeyValuePair<int, int> kv in pressure)
                    if (kv.Value >= 2)
                        _pressuredFor[kv.Key] = (_pressuredFor.TryGetValue(kv.Key, out float old) ? old : 0f) + passDt;
            }

            // lone enemies: no teammate within 3 m
            _loneEnemies.Clear();
            foreach (Fighter e in w.Agents)
            {
                if (!e.Alive) continue;
                bool lone = true;
                foreach (Fighter mate in w.Agents)
                {
                    if (!mate.Alive || mate.Id == e.Id || mate.Team != e.Team) continue;
                    if ((mate.Pos - e.Pos).LengthSquared() <= 9f) { lone = false; break; }
                }
                if (lone) _loneEnemies.Add(e.Id);
            }

            // enemies attacking an ally under 2+ local attackers = help candidates
            var pressuredAllyHint = new HashSet<int>();
            foreach (Fighter attacker in w.Agents)
            {
                if (!attacker.Alive || TargetOf(attacker) < 0) continue;
                Fighter victim = w.ById(TargetOf(attacker));
                if (victim == null || !victim.Alive || victim.Team == attacker.Team) continue;
                if (pressure.TryGetValue(victim.Id, out int n) && n >= 2) pressuredAllyHint.Add(attacker.Id);
            }

            // team line facing: average facing per team (for flank + backline)
            var lineFacing = new Dictionary<int, Vector2>();
            var lineCount = new Dictionary<int, int>();
            foreach (Fighter a in w.Agents)
            {
                if (!a.Alive) continue;
                lineFacing[a.Team] = (lineFacing.TryGetValue(a.Team, out Vector2 v) ? v : Vector2.Zero) + a.Face;
                lineCount[a.Team] = lineCount.TryGetValue(a.Team, out int n) ? n + 1 : 1;
            }
            foreach (int team in lineFacing.Keys.ToList())
                if (lineFacing[team].LengthSquared() > 0.0001f)
                    lineFacing[team] = Vector2.Normalize(lineFacing[team]);

            var context = new ManagedSuggestCommit.CombatContext
            {
                StabilizeGroupOpening = true,
                IsLive = id => w.ById(id) is Fighter live && live.Alive,
                HoldsBlock = id => w.ById(id) is Fighter guard && guard.Alive && guard.Combat.Phase == Exchange.Stage.Block,
                CanAttack = (a, b) => w.ById(a) is Fighter actor && Exchange.CanTakeTemporaryAttack(w, actor, w.ById(b)),
                CanSwitchTo = (a, b) => w.ById(a) is Fighter aimer && Exchange.CanAimTemporaryAttack(w, aimer, w.ById(b)),
                AtFrontContact = id => Frontline.Frames.TryGetValue(id, out var frame) && frame.Contact,
                RepositioningUnderPressure = id => w.ById(id) is Fighter moving && moving.PriorityMove
                    && moving.PressurePlan.Step.Length > 0.08f,
                Imminent = (a, b) => w.ById(a) is Fighter actor && w.ById(b) is Fighter foe
                    && Facing.ImminentAttack(foe, actor),
                ReleaseRisk = (a, b) => w.ById(a) is Fighter actor && w.ById(b) is Fighter foe
                    ? actor.Map.ReleaseExposure(Movement.Point(actor.Pos), b, Movement.Point(foe.Pos), Fighter.Reach) : 0f,
                LineFit = GroupOrders.LineFit,
                AllyOn = (a, b) => w.ById(a) is Fighter me && w.ById(b) is Fighter on && w.Agents.Any(ally =>
                    ally.Alive && ally != me && ally.Team == me.Team && TargetOf(ally) == b
                    && (ally.Pos - on.Pos).Length() <= Tactics.GroupStartReach * Fighter.Reach),
                Exposed = (a, b) => w.ById(a) is Fighter from && w.ById(b) is Fighter foe && foe.Alive
                    && foe.Pos != from.Pos
                    && CombatAI.ManagedGroupTactics.Opening(foe.Combat.Phase == Exchange.Stage.Block,
                        foe.Combat.IsAttacking, TargetOf(foe) == a,
                        Vector2.Dot(foe.Face, Vector2.Normalize(from.Pos - foe.Pos))),
                Log = null
            };

            int commits = 0, holds = 0;
            var plans = new List<(List<Fighter> members, F[] fighters, int[] picks)>();
            foreach (int team in new[] { 1, 2 })
            {
                var members = w.Agents.Where(a => a.Alive && a.Team == team && !a.IsPlayer)
                    .OrderBy(a => a.Id).ToList();
                if (members.Count == 0) continue;

                // external claims: the player's focus counts as one allied claim
                var external = new Dictionary<int, int>();
                Fighter player = w.PlayerId >= 0 ? w.ById(w.PlayerId) : null;
                int playerFight = -1;
                if (player != null && player.Alive && player.Team == team && PlayerFocus.Target >= 0)
                {
                    external[PlayerFocus.Target] = 1;
                    if (w.ById(PlayerFocus.Target) is Fighter foe && foe.Alive
                        && (player.Pos - foe.Pos).Length() <= 1.05f * Fighter.Reach)
                        playerFight = foe.Id;
                }

                F[] fighters = new F[members.Count];
                for (int i = 0; i < members.Count; i++)
                {
                    Fighter a = members[i];
                    fighters[i] = new F
                    {
                        Id = a.Id,
                        Team = a.Team,
                        Reach = Fighter.Reach,
                        Current = a.Committed,
                        Held = a.Combat.IsAttacking,
                        HeldReason = a.Combat.IsAttacking ? a.Combat.Phase.ToString() : null,
                        BackLine = false,
                        PendingWrite = false,
                        CurrentIncoming = a.Committed >= 0 && w.ById(a.Committed) is Fighter cur
                            && cur.Alive && TargetOf(cur) == a.Id,
                        CurrentInMeleeFront = a.Committed >= 0 && w.ById(a.Committed) is Fighter mf
                            && mf.Alive && (mf.Pos - a.Pos).Length() <= Fighter.Reach
                            && Front(a, mf) >= 0.5f,
                        CurrentBlocked = false,
                        PendingNearby = false,
                        HoldTarget = a.Committed,
                        HoldAge = w.Now - a.CommittedAt,
                        Options = BuildOptions(w, a, pressuredAllyHint, closeMelee, pressure, lineFacing)
                    };
                }

                int[] picks = ManagedSuggestCommit.Commit(fighters, external, _pressuredFor,
                    _loneEnemies, w.Now, context, null, playerFight);
                plans.Add((members, fighters, picks));
            }
            // Both teams plan from the same pre-publication commitments.
            int previousAttempts = ManagedSuggestCommit.TemporaryAttempts;
            foreach (var (members, fighters, picks) in plans)
            {
                for (int i = 0; i < members.Count; i++)
                {
                    int pick = picks[i];
                    if (pick != members[i].Committed && pick >= 0)
                        SimLog.Write($"[PICK] t={w.Now:F2} pass={Pass} #{members[i].Id} cur=#{members[i].Committed} -> pick=#{pick} why={fighters[i].Why ?? "-"}");
                    else if (pick == -2 && members[i].Committed >= 0)
                        SimLog.Write($"[PICK] t={w.Now:F2} pass={Pass} #{members[i].Id} cur=#{members[i].Committed} -> RELEASE why={fighters[i].Why ?? "-"}");
                    if (pick == -1) continue;                       // keep incumbent
                    if (pick == -2)                                 // explicit hold/support: release
                    {
                        if (members[i].Committed >= 0) { members[i].Committed = -1; holds++; }
                        continue;
                    }
                    if (pick != members[i].Committed && w.ById(pick) is Fighter valid && valid.Alive)
                    {
                        if (members[i].Committed >= 0) w.Flips++;
                        members[i].Committed = pick;
                        members[i].CommittedAt = w.Now;
                        commits++;
                    }
                }
                // publish confirmation back into the temp-switch state machine
                foreach (Fighter a in members)
                    ManagedSuggestCommit.ConfirmPublished(a.Id, a.Committed, w.Now);
            }
            if (previousAttempts != ManagedSuggestCommit.TemporaryAttempts)
                SimLog.Write($"[TEMP-STATS] t={w.Now:F2} attempts={ManagedSuggestCommit.TemporaryAttempts} simulatedSuccesses={ManagedSuggestCommit.TemporarySuccesses}");
            w.CommitsThisPass = commits;
            LastPassSummary = $"pass={Pass} newPicks={commits} releases={holds} flips={w.Flips} pressured={_pressuredFor.Count}";
        }

        // Mirrors BuildSnapshot's candidate construction: radius rules, grades,
        // lead/projected distances, crossing pairs, pressured allies, flank.
        private C[] BuildOptions(World w, Fighter self, HashSet<int> pressuredAllyHint,
            HashSet<int> closeMelee, Dictionary<int, int> pressure, Dictionary<int, Vector2> lineFacing)
        {
            float reach = Fighter.Reach;
            var raw = new List<C>();
            bool unengaged = self.Committed < 0;
            bool onPile = self.Committed >= 0 && w.Agents.Count(x => x.Alive && TargetOf(x) == self.Committed) >= 2;
            float radius = onPile ? Math.Max(15f, Math.Min(8f, 5f * reach)) : Math.Min(8f, 4f * reach);
            Fighter current = self.Committed >= 0 ? w.ById(self.Committed) : null;
            float incumbentOffset = current != null && current.Alive ? (current.Pos - self.Pos).Length() : 0f;
            float incomingRange = Math.Max(ManagedChargeTargetPlanner.IncomingMeters, incumbentOffset * 1.35f + 2f);

            foreach (Fighter e in w.Agents)
            {
                if (!e.Alive || e.Team == self.Team || e.Id == self.Id) continue;
                Vector2 toEnemy = e.Pos - self.Pos;
                float flatDistance = toEnemy.Length();
                if (flatDistance < 0.05f) continue;
                bool incumbent = e.Id == self.Committed;
                if (!GroupOrders.AllowsTarget(self.Id, e.Id, flatDistance, reach, incumbent, recentHit: false))
                    continue;
                bool incoming = TargetOf(e) == self.Id;
                bool helpingAlly = pressuredAllyHint.Contains(e.Id);
                if (!unengaged && !incumbent && !(incoming && flatDistance <= incomingRange)
                    && !(helpingAlly && flatDistance <= ManagedChargeTargetPlanner.HelpMeters)
                    && flatDistance > Math.Max(radius, ManagedChargeTargetPlanner.ReliefMeters)) continue;

                Vector2 unitTarget = toEnemy / flatDistance;
                float front = self.Face.LengthSquared() > 0.0001f
                    ? Vector2.Dot(Vector2.Normalize(self.Face), unitTarget) : 0f;
                Vector2 relativeVelocity = e.Vel - self.Vel;
                Vector2 projectedOffset = toEnemy + relativeVelocity * 0.5f;
                float projected = Math.Max(0.2f, projectedOffset.Length() / reach);
                float distance = flatDistance / reach;

                int pressuredAlly = -1;
                if (!incoming && TargetOf(e) >= 0 && w.ById(TargetOf(e)) is Fighter victim
                    && victim.Alive && victim.Team == self.Team && closeMelee.Contains(e.Id)
                    && pressure.TryGetValue(victim.Id, out int attackers) && attackers >= 2)
                    pressuredAlly = victim.Id;

                Vector2 actorLead = self.Pos + self.Vel * LeadSeconds;
                Vector2 enemyLead = e.Pos + e.Vel * LeadSeconds;
                float leadDistance = (enemyLead - actorLead).Length();
                int crossing = CountCrossings(w, self, e, actorLead, enemyLead);
                bool flank = false;
                if (lineFacing.TryGetValue(self.Team, out Vector2 teamFacing)
                    && teamFacing.LengthSquared() > 0.0001f)
                    flank = Vector2.Dot(teamFacing, unitTarget) < 0.5f;

                float grade = ManagedChargeTargetPlanner.Grade(distance, projected, front, incumbent)
                    / (1f + 0.5f * Math.Min(crossing, 2));
                if (grade <= 0f || grade >= float.PositiveInfinity) continue;

                // whiteboard path validity: obstacles stretch or block routes
                float pathDistance = w.PathDistance(self.Pos, e.Pos);
                raw.Add(new C(e.Id, grade, flatDistance, front, incoming, false,
                    projectedDistance: projectedOffset.Length(), pathDistance: pathDistance,
                    pressuredAlly: pressuredAlly, crossing: crossing,
                    leadDistance: leadDistance, flank: flank));
            }
            if (raw.Count == 0) return Array.Empty<C>();

            int currentId = self.Committed;
            raw.Sort((x, y) =>
            {
                int xPriority = x.Id == currentId ? 4 : ManagedChargeTargetPlanner.Threat(x) > 0 ? ManagedChargeTargetPlanner.Threat(x) + 1 : ManagedChargeTargetPlanner.LocalRelief(x) ? 1 : 0;
                int yPriority = y.Id == currentId ? 4 : ManagedChargeTargetPlanner.Threat(y) > 0 ? ManagedChargeTargetPlanner.Threat(y) + 1 : ManagedChargeTargetPlanner.LocalRelief(y) ? 1 : 0;
                if (xPriority != yPriority) return yPriority.CompareTo(xPriority);
                if (x.Grade != y.Grade) return y.Grade.CompareTo(x.Grade);
                return x.Id.CompareTo(y.Id);
            });
            return raw.ToArray();
        }

        private static float Front(Fighter a, Fighter b)
        {
            Vector2 d = b.Pos - a.Pos;
            float len = d.Length();
            if (len < 0.001f) return 1f;
            return Vector2.Dot(a.Face, d / len);
        }

        // Fighting pairs whose gap the route passes through (production
        // CountCrossings, simplified to static positions at whiteboard scale).
        private int CountCrossings(World w, Fighter self, Fighter enemy, Vector2 actorLead, Vector2 enemyLead)
        {
            Vector2 route = enemyLead - actorLead;
            if (route.LengthSquared() < 0.0001f) return 0;
            int count = 0;
            var seen = new HashSet<long>();
            foreach (Fighter p in w.Agents)
            {
                if (!p.Alive || TargetOf(p) < 0) continue;
                Fighter q = w.ById(TargetOf(p));
                if (q == null || !q.Alive || TargetOf(q) != p.Id || q.Team == p.Team) continue;
                if (p.Id == self.Id || q.Id == self.Id || p.Id == enemy.Id || q.Id == enemy.Id) continue;
                long key = Math.Min(p.Id, q.Id) * 100000L + Math.Max(p.Id, q.Id);
                if (!seen.Add(key)) continue;
                Vector2 pa = p.Pos + p.Vel * LeadSeconds, pb = q.Pos + q.Vel * LeadSeconds;
                if ((pb - pa).LengthSquared() > 1.8f * 1.8f) continue;
                Vector2 between = pb - pa;
                float sideA = between.X * (actorLead.Y - pa.Y) - between.Y * (actorLead.X - pa.X);
                float sideB = between.X * (enemyLead.Y - pa.Y) - between.Y * (enemyLead.X - pa.X);
                if (sideA * sideB >= 0f) continue;   // same side: route does not cross the pair
                // crossing point must lie between us and the enemy
                float sideC = route.X * (pa.Y - actorLead.Y) - route.Y * (pa.X - actorLead.X);
                float sideD = route.X * (pb.Y - actorLead.Y) - route.Y * (pb.X - actorLead.X);
                if (sideC * sideD >= 0f) continue;
                count++;
            }
            return count;
        }
    }
}
