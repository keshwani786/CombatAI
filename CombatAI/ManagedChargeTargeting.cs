using System;
using System.Collections.Generic;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace CombatAI
{
    // Mission-owned publisher for the pure ManagedChargeTargetPlanner. The
    // planner is recomputed from one main-thread snapshot; this class is the
    // only writer and uses positive public target writes only.
    internal sealed class ManagedChargeTargeting
    {
        private const float CadenceSeconds = 0.30f;
        private const float PathTtlSeconds = 0.8f;
        private const int PathBudgetPerPass = 40;
        private const int MaxPublicationLogs = 80;

        private readonly Dictionary<Agent, Agent> _owned = new Dictionary<Agent, Agent>();
        private readonly Dictionary<Agent, float> _issuedAt = new Dictionary<Agent, float>();
        private readonly Dictionary<long, PathEntry> _pathCache = new Dictionary<long, PathEntry>();
        private readonly List<Agent> _releaseBuffer = new List<Agent>();
        private float _nextPlanAt = -1f;
        private int _pathRotation;
        private int _pathBudget;
        private int _logCount;
        private int _errorCount;
        private bool _scopeLogged;

        private struct PathEntry
        {
            public float Time, Distance;
            public Vec3 ActorPosition, TargetPosition;
        }

        private struct AgentSample
        {
            public Agent Agent;
            public int Id;
            public Team Team;
            public Vec3 Position;
            public Vec3 Velocity;
        }

        private sealed class ActorSnapshot
        {
            public Agent Agent;
            public int Id;
            public int Team;
            public float Reach;
            public bool Held;
            public bool CurrentInMeleeFront;
            public Agent Current;
            public readonly List<ManagedChargeTargetPlanner.Candidate> Options = new List<ManagedChargeTargetPlanner.Candidate>(5);
            public readonly HashSet<int> Validated = new HashSet<int>();
        }

        internal static bool ArenaActive(Mission m)
            => m != null && CombatAiState.OverrideEnabled && CombatAiState.ManagedChargeTargets
                && CombatAiState.ArenaFightActive && CombatAiState.GroupFightMode && CombatAiState.GroupFree
                && GroupLineup.Phase == GroupLineup.Ph.Fight;

        private static bool FieldActive(Mission m)
        {
            if (m == null || !CombatAiState.OverrideEnabled || !CombatAiState.ManagedChargeTargets
                || m.Mode != MissionMode.Battle || !m.IsFieldBattle || m.IsNavalBattle) return false;
            return !(CombatAiState.DuelMode || CombatAiState.SparMode || CombatAiState.GroupFightMode
                || CombatAiState.DuoAttackMode || CombatAiState.LookTestMode || CombatAiState.ContinuousAttackMode
                || CombatAiState.PerfectBlockMode || CombatAiState.FaceFrameMode || CombatAiState.EvadeMode
                || CombatAiState.CavDuelMode || CombatAiState.DefenseOnly || CombatAiState.AngleDodgeMode
                || CombatAiState.LookOnlyMode || CombatAiState.HoldSpinMode || CombatAiState.LockThrashMode
                || CombatAiState.CbTargetMode);
        }

        internal void Forget(Agent agent)
        {
            if (agent == null) return;
            _owned.Remove(agent);
            _issuedAt.Remove(agent);
        }

        internal void Reset()
        {
            _releaseBuffer.Clear();
            foreach (KeyValuePair<Agent, Agent> pair in _owned)
                _releaseBuffer.Add(pair.Key);
            foreach (Agent agent in _releaseBuffer)
                RestoreAutoIfLive(agent);
            _owned.Clear();
            _issuedAt.Clear();
            _pathCache.Clear();
            _nextPlanAt = -1f;
            _scopeLogged = false;
            _errorCount = 0;
        }

        internal void ReleaseOutOfScope(Mission mission)
        {
            if (_owned.Count == 0) return;
            bool arena = ArenaActive(mission);
            bool field = !arena && FieldActive(mission);
            _releaseBuffer.Clear();
            foreach (KeyValuePair<Agent, Agent> pair in _owned)
            {
                Agent agent = pair.Key;
                bool keep = false;
                try { keep = InScope(agent, mission, arena, field); }
                catch (Exception) { }
                if (!keep) _releaseBuffer.Add(agent);
            }
            foreach (Agent agent in _releaseBuffer)
                ReleaseOwned(agent);
        }

        internal void Tick(Mission mission)
        {
            if (mission == null) return;
            bool arena = ArenaActive(mission);
            bool field = !arena && FieldActive(mission);
            if (!arena && !field) return;
            float now = mission.CurrentTime;
            if (now < _nextPlanAt) return;
            _nextPlanAt = now + CadenceSeconds;
            try { PlanAndPublish(mission, arena, field, now); }
            catch (Exception ex)
            {
                if (_errorCount < 4)
                {
                    _errorCount++;
                    CombatAiLog.Log($"[MCHARGE] planner pass failed: {ex.GetType().Name}");
                }
            }
        }

        private void PlanAndPublish(Mission mission, bool arena, bool field, float now)
        {
            if (!_scopeLogged)
            {
                _scopeLogged = true;
                CombatAiLog.Log($"[MCHARGE] scope={(arena ? "arena" : "field")} managed targeting; group FSM off; native movement/attacks");
            }

            var targets = new Dictionary<Agent, Agent>();
            var samples = new Dictionary<Agent, AgentSample>();
            var agentById = new Dictionary<int, Agent>();
            var targetPoolByTeam = new Dictionary<int, List<AgentSample>>();
            foreach (Agent agent in mission.Agents)
            {
                if (agent == null) continue;
                bool live = false;
                try { live = agent.IsActive() && agent.Health > 0f; }
                catch (Exception) { }
                if (!live) continue;
                agentById[agent.Index] = agent;
                Agent target = null;
                if (live)
                {
                    try { target = agent.GetTargetAgent(); } catch (Exception) { }
                    targets[agent] = target;
                }
                samples[agent] = new AgentSample
                {
                    Agent = agent,
                    Id = agent.Index,
                    Team = agent.Team,
                    Position = agent.Position,
                    Velocity = agent.Velocity
                };
                bool targetable = false;
                try
                {
                    targetable = live && agent.IsHuman && !agent.HasMount
                        && (!arena || CombatAiState.ArenaRoster.Contains(agent.Index));
                }
                catch (Exception) { }
                if (targetable && agent.Team != null)
                {
                    int team = agent.Team.TeamIndex;
                    if (!targetPoolByTeam.TryGetValue(team, out List<AgentSample> teamPool))
                        targetPoolByTeam[team] = teamPool = new List<AgentSample>();
                    teamPool.Add(samples[agent]);
                }
            }

            List<Agent> scoped = new List<Agent>();
            foreach (Agent agent in mission.Agents)
            {
                bool inScope = false;
                try { inScope = InScope(agent, mission, arena, field); }
                catch (Exception) { }
                if (inScope) scoped.Add(agent);
            }
            if (scoped.Count == 0) return;
            scoped.Sort((x, y) => x.Index.CompareTo(y.Index));

            _pathBudget = PathBudgetPerPass;
            int start = field && scoped.Count > 0 ? _pathRotation++ % scoped.Count : 0;
            Dictionary<int, ActorSnapshot> snapshots = new Dictionary<int, ActorSnapshot>();
            Dictionary<int, List<ActorSnapshot>> teams = new Dictionary<int, List<ActorSnapshot>>();
            for (int n = 0; n < scoped.Count; n++)
            {
                Agent agent = scoped[(start + n) % scoped.Count];
                ActorSnapshot snapshot = BuildSnapshot(agent, mission, arena, now, targets, samples, targetPoolByTeam, agentById);
                if (snapshot == null) continue;
                snapshots[snapshot.Id] = snapshot;
                if (!teams.TryGetValue(snapshot.Team, out List<ActorSnapshot> members))
                    teams[snapshot.Team] = members = new List<ActorSnapshot>();
                members.Add(snapshot);
            }
            Dictionary<int, Dictionary<int, int>> externalByTeam = ExternalClaims(mission, targets, snapshots);

            var allPublications = new List<Publication>();
            var desiredByActor = new Dictionary<int, int>();
            foreach (KeyValuePair<int, List<ActorSnapshot>> teamPair in teams)
            {
                List<ActorSnapshot> members = teamPair.Value;
                members.Sort((x, y) => x.Id.CompareTo(y.Id));
                ManagedChargeTargetPlanner.Fighter[] fighters = new ManagedChargeTargetPlanner.Fighter[members.Count];
                for (int i = 0; i < members.Count; i++)
                {
                    ActorSnapshot snapshot = members[i];
                    fighters[i] = new ManagedChargeTargetPlanner.Fighter
                    {
                        Id = snapshot.Id,
                        Current = snapshot.Current != null ? snapshot.Current.Index : -1,
                        Held = snapshot.Held,
                        CurrentInMeleeFront = snapshot.CurrentInMeleeFront,
                        Options = snapshot.Options.ToArray()
                    };
                }
                externalByTeam.TryGetValue(teamPair.Key, out Dictionary<int, int> external);
                int[] picks = ManagedChargeTargetPlanner.Plan(fighters,
                    external ?? new Dictionary<int, int>());
                CollectTeamPlan(mission, arena, members, picks, agentById, allPublications, desiredByActor);
            }
            PublishCollectedPlans(mission, arena, field, now, allPublications, desiredByActor, snapshots);
        }

        private ActorSnapshot BuildSnapshot(Agent actor, Mission mission, bool arena, float now,
            Dictionary<Agent, Agent> targets, Dictionary<Agent, AgentSample> samples,
            Dictionary<int, List<AgentSample>> targetPoolByTeam, Dictionary<int, Agent> agentById)
        {
            if (actor == null || actor.Team == null || !samples.TryGetValue(actor, out AgentSample actorSample)) return null;
            float reach = ReachOf(actor);
            Agent current = null;
            try { targets.TryGetValue(actor, out current); } catch (Exception) { }
            bool currentValid = IsTargetValid(actor, current, mission, arena);
            if (!currentValid) current = null;

            ActorSnapshot snapshot = new ActorSnapshot
            {
                Agent = actor,
                Id = actor.Index,
                Team = actor.Team.TeamIndex,
                Reach = reach,
                Current = current,
                CurrentInMeleeFront = current != null && samples.TryGetValue(current, out AgentSample incumbentSample)
                    && InMeleeFront(actor, incumbentSample.Position.AsVec2 - actorSample.Position.AsVec2, reach),
                Held = current != null && IsAttackStage(actor)
            };
            if (snapshot.Held) return snapshot;

            List<ManagedChargeTargetPlanner.Candidate> raw = new List<ManagedChargeTargetPlanner.Candidate>(8);
            Vec2 actorPos = actorSample.Position.AsVec2;
            Vec2 heading = HeadingFor(actor, arena);
            float radius = MathF.Min(8f, 3f * reach);
            foreach (KeyValuePair<int, List<AgentSample>> teamPool in targetPoolByTeam)
            {
                if (teamPool.Key == actor.Team.TeamIndex || teamPool.Value.Count == 0) continue;
                Team enemyTeam = teamPool.Value[0].Team;
                bool hostileTeams = false;
                try { hostileTeams = enemyTeam != null && (actor.Team.IsEnemyOf(enemyTeam) || enemyTeam.IsEnemyOf(actor.Team)); }
                catch (Exception) { }
                if (!hostileTeams) continue;
                foreach (AgentSample enemySample in teamPool.Value)
                {
                    Agent enemy = enemySample.Agent;
                    if (enemy == actor || !IsTargetValid(actor, enemy, mission, arena)) continue;
                    Vec2 toEnemy = enemySample.Position.AsVec2 - actorPos;
                    float flatDistance = toEnemy.Length;
                    if (flatDistance > radius || flatDistance <= 0.001f) continue;

                    Vec2 unitTarget = toEnemy / flatDistance;
                    float front = heading.LengthSquared > 0.0001f
                        ? Vec2.DotProduct(heading.Normalized(), unitTarget) : 0f;
                    Vec2 relativeVelocity = (enemySample.Velocity - actorSample.Velocity).AsVec2;
                    Vec2 projectedOffset = toEnemy + relativeVelocity * 0.5f;
                    float projected = MathF.Max(0.2f, projectedOffset.Length / reach);
                    float distance = flatDistance / reach;
                    bool incoming = targets.TryGetValue(enemy, out Agent enemyTarget) && ReferenceEquals(enemyTarget, actor);
                    bool incumbent = current != null && enemy.Index == current.Index;
                    float grade = ManagedChargeTargetPlanner.Grade(distance, projected, front, incumbent);
                    if (grade > 0f && grade < float.PositiveInfinity)
                        raw.Add(new ManagedChargeTargetPlanner.Candidate(enemy.Index, grade, distance, front, incoming));
                }
            }
            if (raw.Count == 0)
            {
                if (current != null) snapshot.Held = true;
                return snapshot;
            }

            raw.Sort((x, y) => x.Grade != y.Grade ? y.Grade.CompareTo(x.Grade) : x.Id.CompareTo(y.Id));
            int take = Math.Min(4, raw.Count);
            List<ManagedChargeTargetPlanner.Candidate> shortlist = new List<ManagedChargeTargetPlanner.Candidate>(5);
            bool currentIncluded = false;
            for (int i = 0; i < take; i++)
            {
                shortlist.Add(raw[i]);
                if (current != null && raw[i].Id == current.Index) currentIncluded = true;
            }
            if (current != null && !currentIncluded)
                for (int i = take; i < raw.Count; i++)
                    if (raw[i].Id == current.Index)
                    {
                        shortlist.Add(raw[i]);
                        break;
                    }

            foreach (ManagedChargeTargetPlanner.Candidate candidate in shortlist)
            {
                if (!agentById.TryGetValue(candidate.Id, out Agent enemy) || enemy == null) continue;
                if (ValidatePath(actor, enemy, now))
                {
                    snapshot.Options.Add(candidate);
                    snapshot.Validated.Add(candidate.Id);
                }
            }
            if (snapshot.Options.Count == 0 && current != null) snapshot.Held = true;
            return snapshot;
        }

        private void CollectTeamPlan(Mission mission, bool arena, List<ActorSnapshot> members, int[] picks,
            Dictionary<int, Agent> agentById, List<Publication> publications, Dictionary<int, int> desiredByActor)
        {
            for (int i = 0; i < members.Count; i++)
            {
                ActorSnapshot snapshot = members[i];
                Agent actor = snapshot.Agent;
                int desiredId = picks[i];
                desiredByActor[members[i].Id] = desiredId;
                if (desiredId < 0)
                {
                    if (_owned.ContainsKey(actor)) ReleaseOwned(actor);
                    continue;
                }
                if (!agentById.TryGetValue(desiredId, out Agent desired) || !IsTargetValid(actor, desired, mission, arena))
                {
                    if (_owned.ContainsKey(actor)) ReleaseOwned(actor);
                    continue;
                }

                Agent engineCurrent = null;
                try { engineCurrent = actor.GetTargetAgent(); } catch (Exception) { }
                bool alreadyOwned = _owned.TryGetValue(actor, out Agent ownedTarget);
                if (engineCurrent == desired)
                {
                    if (alreadyOwned) _owned[actor] = desired;
                    continue;
                }
                if (!snapshot.Validated.Contains(desiredId))
                {
                    if (_owned.ContainsKey(actor)) ReleaseOwned(actor);
                    continue;
                }
                if (alreadyOwned && ownedTarget == desired) continue;
                publications.Add(new Publication
                {
                    Snapshot = snapshot,
                    Target = desired,
                    AlreadyOwned = alreadyOwned,
                    PairKey = 0
                });
            }
        }

        private void PublishCollectedPlans(Mission mission, bool arena, bool field, float now,
            List<Publication> publications, Dictionary<int, int> desiredByActor, Dictionary<int, ActorSnapshot> snapshots)
        {
            int nextPairKey = 1;
            for (int i = 0; i < publications.Count; i++)
            {
                Publication first = publications[i];
                if (first.PairKey != 0 || first.Snapshot.Current == null) continue;
                ActorSnapshot counterpart = null;
                foreach (KeyValuePair<int, ActorSnapshot> snapshotPair in snapshots)
                {
                    ActorSnapshot candidate = snapshotPair.Value;
                    if (candidate.Id == first.Snapshot.Id || candidate.Team != first.Snapshot.Team
                        || candidate.Current == null || candidate.Current.Index != first.Target.Index
                        || !desiredByActor.TryGetValue(candidate.Id, out int candidateDesired)
                        || candidateDesired != first.Snapshot.Current.Index) continue;
                    counterpart = candidate;
                    break;
                }
                if (counterpart == null) continue;

                int counterpartPublication = -1;
                for (int j = 0; j < publications.Count; j++)
                    if (j != i && publications[j].Snapshot.Id == counterpart.Id)
                    {
                        counterpartPublication = j;
                        break;
                    }
                if (counterpartPublication >= 0)
                {
                    Publication second = publications[counterpartPublication];
                    if (second.PairKey != 0) continue;
                    first.PairKey = nextPairKey;
                    second.PairKey = nextPairKey;
                    publications[i] = first;
                    publications[counterpartPublication] = second;
                    nextPairKey++;
                }
                else
                {
                    Agent counterpartCurrent = null;
                    try { counterpartCurrent = counterpart.Agent.GetTargetAgent(); } catch (Exception) { }
                    if (counterpartCurrent != first.Snapshot.Current)
                    {
                        first.PairKey = -1;
                        publications[i] = first;
                    }
                }
            }

            var valid = new List<Publication>(publications.Count);
            var pairMembers = new Dictionary<int, List<Publication>>();
            foreach (Publication publication in publications)
            {
                if (publication.PairKey <= 0) continue;
                if (!pairMembers.TryGetValue(publication.PairKey, out List<Publication> pair))
                    pairMembers[publication.PairKey] = pair = new List<Publication>(2);
                pair.Add(publication);
            }
            var processedPairs = new HashSet<int>();
            foreach (Publication publication in publications)
            {
                if (publication.PairKey == 0)
                {
                    if (ValidatePublication(publication, mission, arena, field)) valid.Add(publication);
                    continue;
                }
                if (publication.PairKey < 0 || processedPairs.Contains(publication.PairKey)) continue;
                processedPairs.Add(publication.PairKey);
                List<Publication> pair = pairMembers[publication.PairKey];
                if (pair.Count != 2) continue;
                bool firstValid = ValidatePublication(pair[0], mission, arena, field);
                bool secondValid = ValidatePublication(pair[1], mission, arena, field);
                if (firstValid && secondValid)
                {
                    valid.Add(pair[0]);
                    valid.Add(pair[1]);
                }
            }

            var writtenPairs = new HashSet<int>();
            for (int i = 0; i < valid.Count; i++)
            {
                Publication publication = valid[i];
                if (publication.PairKey != 0)
                {
                    if (publication.PairKey < 0 || writtenPairs.Contains(publication.PairKey)) continue;
                    writtenPairs.Add(publication.PairKey);
                    Publication other = default;
                    bool found = false;
                    for (int j = i + 1; j < valid.Count; j++)
                        if (valid[j].PairKey == publication.PairKey)
                        {
                            other = valid[j];
                            found = true;
                            break;
                        }
                    if (!found) continue;
                    if (!LiveWriteReady(publication, mission, arena, field)
                        || !LiveWriteReady(other, mission, arena, field)) continue;
                    if (WritePublication(publication, now)) WritePublication(other, now);
                    continue;
                }
                if (LiveWriteReady(publication, mission, arena, field))
                    WritePublication(publication, now);
            }

            _releaseBuffer.Clear();
            foreach (KeyValuePair<Agent, Agent> pair in _owned)
            {
                Agent actor = pair.Key;
                Agent wanted = pair.Value;
                if (actor == null || wanted == null || actor.Mission != mission) continue;
                Agent effective = null;
                try { effective = actor.GetTargetAgent(); } catch (Exception) { }
                if (effective == wanted) continue;
                if (!_issuedAt.TryGetValue(actor, out float issued) || now - issued <= 0.65f) continue;
                _releaseBuffer.Add(actor);
            }
            foreach (Agent actor in _releaseBuffer)
                ReleaseOwned(actor);
        }

        private bool ValidatePublication(Publication publication, Mission mission, bool arena, bool field)
        {
            Agent actor = publication.Snapshot.Agent;
            Agent target = publication.Target;
            if (!InScope(actor, mission, arena, field) || IsAttackStage(actor)
                || !IsTargetValid(actor, target, mission, arena)
                || !publication.Snapshot.Validated.Contains(target.Index)) return false;
            return ValidatePath(actor, target, mission.CurrentTime);
        }

        private struct Publication
        {
            public ActorSnapshot Snapshot;
            public Agent Target;
            public bool AlreadyOwned;
            public int PairKey;
        }

        private bool LiveWriteReady(Publication publication, Mission mission, bool arena, bool field)
        {
            Agent actor = publication.Snapshot.Agent;
            Agent target = publication.Target;
            return InScope(actor, mission, arena, field) && !IsAttackStage(actor)
                && IsTargetValid(actor, target, mission, arena);
        }

        private bool WritePublication(Publication publication, float now)
        {
            Agent actor = publication.Snapshot.Agent;
            try
            {
                if (!publication.AlreadyOwned)
                    actor.SetAutomaticTargetSelection(false);
                actor.SetTargetAgent(publication.Target);
                _owned[actor] = publication.Target;
                _issuedAt[actor] = now;
                if (_logCount < MaxPublicationLogs)
                {
                    _logCount++;
                    CombatAiLog.Log($"[MCHARGE] agent=#{actor.Index} target=#{publication.Target.Index} team={publication.Snapshot.Team}");
                }
                return true;
            }
            catch (Exception ex)
            {
                try
                {
                    if (actor != null && actor.Mission != null && actor.IsActive() && actor.IsHuman)
                        actor.SetAutomaticTargetSelection(true);
                }
                catch (Exception) { }
                Forget(actor);
                if (_errorCount < 4)
                {
                    _errorCount++;
                    CombatAiLog.Log($"[MCHARGE] target write failed agent=#{(actor != null ? actor.Index : -1)}: {ex.GetType().Name}");
                }
                return false;
            }
        }

        private Dictionary<int, Dictionary<int, int>> ExternalClaims(Mission mission,
            Dictionary<Agent, Agent> targets, Dictionary<int, ActorSnapshot> snapshots)
        {
            Dictionary<int, Dictionary<int, int>> result = new Dictionary<int, Dictionary<int, int>>();
            foreach (KeyValuePair<Agent, Agent> pair in targets)
            {
                Agent agent = pair.Key;
                Agent target = pair.Value;
                if (agent == null || target == null || agent.Team == null || target.Mission != mission) continue;
                if (snapshots.TryGetValue(agent.Index, out ActorSnapshot snapshot) && ReferenceEquals(snapshot.Agent, agent)) continue;
                bool liveTarget = false;
                try { liveTarget = target.IsActive() && target.Health > 0f; }
                catch (Exception) { }
                if (!liveTarget) continue;
                bool hostile = false;
                try { hostile = agent.IsEnemyOf(target); } catch (Exception) { }
                if (!hostile) continue;
                int team = agent.Team.TeamIndex;
                if (!result.TryGetValue(team, out Dictionary<int, int> claims))
                    result[team] = claims = new Dictionary<int, int>();
                claims[target.Index] = claims.TryGetValue(target.Index, out int count) ? count + 1 : 1;
            }
            return result;
        }

        private bool ValidatePath(Agent actor, Agent target, float now)
        {
            Vec3 actorPosition = actor.Position;
            Vec3 targetPosition = target.Position;
            long key = ((long)(uint)actor.Index << 32) | (uint)target.Index;
            if (_pathCache.TryGetValue(key, out PathEntry entry)
                && now - entry.Time <= PathTtlSeconds
                && (entry.ActorPosition - actorPosition).Length <= 0.5f
                && (entry.TargetPosition - targetPosition).Length <= 0.5f)
                return PathAcceptable(entry.Distance, (targetPosition.AsVec2 - actorPosition.AsVec2).Length);

            if (_pathBudget <= 0) return false;
            _pathBudget--;
            float path;
            try { path = actor.GetPathDistanceToPoint(ref targetPosition); }
            catch (Exception) { return false; }
            if (!float.IsNaN(path) && !float.IsInfinity(path))
            {
                if (_pathCache.Count > 8192) _pathCache.Clear();
                _pathCache[key] = new PathEntry
                {
                    Time = now,
                    Distance = path,
                    ActorPosition = actorPosition,
                    TargetPosition = targetPosition
                };
            }
            return PathAcceptable(path, (targetPosition.AsVec2 - actorPosition.AsVec2).Length);
        }

        private static bool PathAcceptable(float path, float flatDistance)
            => !(path < 0f || float.IsNaN(path) || float.IsInfinity(path) || path >= 1e5f
                || path > 2.5f * MathF.Max(0.75f, flatDistance));

        private static bool InScope(Agent agent, Mission mission, bool arena, bool field)
        {
            if (agent == null || mission == null || agent.Mission != mission
                || !agent.IsActive() || agent.Health <= 0f || !agent.IsHuman || !agent.IsAIControlled
                || agent.IsMainAgent || agent.HasMount || agent.Team == null
                || agent.IsRetreating() || agent.IsUsingGameObject
                || (agent.GetScriptedFlags() & Agent.AIScriptedFrameFlags.GoToPosition) != 0) return false;
            WeaponInfo weapon = agent.GetWieldedWeaponInfo(Agent.HandIndex.MainHand);
            if (!weapon.IsValid || !weapon.IsMeleeWeapon || weapon.IsRangedWeapon) return false;
            if (arena) return CombatAiState.ArenaRoster.Contains(agent.Index);
            if (!field) return false;
            Formation formation = agent.Formation;
            if (formation == null || agent.IsDetachedFromFormation) return false;
            MovementOrder order = formation.GetReadonlyMovementOrderReference();
            return (order.OrderEnum == MovementOrder.MovementOrderEnum.Charge
                    || order.OrderEnum == MovementOrder.MovementOrderEnum.ChargeToTarget)
                && order.MovementState == MovementOrder.MovementStateEnum.Charge;
        }

        private static bool IsTargetValid(Agent actor, Agent target, Mission mission, bool arena)
        {
            if (actor == null || target == null || target.Mission != mission
                || !target.IsActive() || target.Health <= 0f || !target.IsHuman || target.HasMount) return false;
            bool hostile;
            try { hostile = actor.IsEnemyOf(target); }
            catch (Exception) { return false; }
            return hostile && (!arena || CombatAiState.ArenaRoster.Contains(target.Index));
        }

        private static bool IsAttackStage(Agent agent)
        {
            try
            {
                Agent.ActionStage stage = agent.GetCurrentActionStage(1);
                return stage == Agent.ActionStage.AttackReady || stage == Agent.ActionStage.AttackQuickReady
                    || stage == Agent.ActionStage.AttackRelease;
            }
            catch (Exception) { return true; }
        }

        private static float ReachOf(Agent agent)
        {
            MissionWeapon weapon = agent.WieldedWeapon;
            float length = !weapon.IsEmpty && weapon.CurrentUsageItem != null
                ? weapon.CurrentUsageItem.WeaponLength / 100f + 0.55f : 1.55f;
            return MathF.Max(0.75f, MathF.Min(3.5f, length));
        }

        private static bool InMeleeFront(Agent actor, Vec2 offset, float reach)
        {
            float d2 = offset.LengthSquared;
            if (!(d2 <= reach * reach)) return false;
            if (d2 < 0.0001f) return true;
            Vec2 facing = actor.GetMovementDirection();
            if (facing.LengthSquared < 0.0001f)
                facing = actor.Frame.rotation.f.AsVec2;
            if (facing.LengthSquared < 0.0001f) return false;
            return Vec2.DotProduct(facing.Normalized(), offset / MathF.Sqrt(d2)) >= 0.50f;
        }

        private static Vec2 HeadingFor(Agent agent, bool arena)
        {
            Vec2 heading = Vec2.Zero;
            try
            {
                if (arena) heading = GroupLineup.FacingDir(agent.Index);
                else if (agent.Formation != null) heading = agent.Formation.Direction;
            }
            catch (Exception) { heading = Vec2.Zero; }
            if (heading.LengthSquared < 0.0001f)
            {
                try { heading = agent.GetMovementDirection(); }
                catch (Exception) { heading = Vec2.Zero; }
            }
            return heading;
        }

        private void ReleaseOwned(Agent agent)
        {
            RestoreAutoIfLive(agent);
            _owned.Remove(agent);
            _issuedAt.Remove(agent);
        }

        private static void RestoreAutoIfLive(Agent agent)
        {
            if (agent == null) return;
            try
            {
                if (agent.Mission != null && agent.IsActive() && agent.IsHuman)
                    agent.SetAutomaticTargetSelection(true);
            }
            catch (Exception) { }
        }
    }
}
