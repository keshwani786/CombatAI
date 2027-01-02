using System;
using System.Collections.Generic;
using System.Diagnostics;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using static CombatAI.ManagedChargeTargetPlanner;

namespace CombatAI
{
    // Mission-owned publisher for the pure ManagedChargeTargetPlanner. The
    // planner is recomputed from one main-thread snapshot; this class is the
    // only writer and uses positive public target writes only.
    internal sealed class ManagedChargeTargeting
    {
        private const float CadenceSeconds = 0.30f;
        private const float RecentHitSeconds = 1.1f;
        private const int MaxPublicationLogs = 80;
        private const int MaxConfirmLogs = 160;
        private const float ConfirmTimeoutSeconds = 1.0f;
        private const int JointKeyBase = 1000000;
        // Movement look-ahead: where each fighter will be if it keeps its
        // current velocity. Used so an exchange is seen before the crossing
        // has already happened, not after.
        private const float LeadSeconds = 0.45f;
        // Two fighters this close who hold each other as targets form a fighting
        // pair; a route between them is the diagonal the player sees.
        private const float PairContactMeters = 1.8f;
        // One sampled player focus supplies BOTH hostile intent and allied coverage.
        private readonly ManagedGroupTactics.PlayerFocus _playerFocus = new ManagedGroupTactics.PlayerFocus();
        private readonly ManagedGroupTactics.Frontline _frontline = new ManagedGroupTactics.Frontline();
        private readonly ManagedGroupCoordination _groupOrders = new ManagedGroupCoordination();
        private readonly Dictionary<Agent, Agent> _sampledIntents = new Dictionary<Agent, Agent>();
        private Mission _frameMission;
        private float _frameAt;
        // A pair this close to the route is an obstacle even when the route does
        // not pass exactly through the gap: the walk has to squeeze past them.
        private const float PairObstacleMeters = 1.2f;

        private static ManagedChargeTargeting _active;
        private readonly Dictionary<Agent, Agent> _owned = new Dictionary<Agent, Agent>();
        private readonly Dictionary<Agent, float> _issuedAt = new Dictionary<Agent, float>();
        private readonly Dictionary<Agent, (Agent Attacker, float Time)> _recentHits =
            new Dictionary<Agent, (Agent, float)>();
        private readonly Dictionary<long, PathEntry> _pathCache = new Dictionary<long, PathEntry>();
        private readonly List<Agent> _releaseBuffer = new List<Agent>();
        private readonly Dictionary<Agent, PendingWrite> _pendingWrites = new Dictionary<Agent, PendingWrite>();
        private readonly List<Agent> _confirmBuffer = new List<Agent>();
        private readonly ManagedChargeTargetPlanner.SwapMemory _swaps = new ManagedChargeTargetPlanner.SwapMemory();
        private readonly Dictionary<int, int> _fixedAssignments = new Dictionary<int, int>();
        private readonly HashSet<int> _fixedSharedActors = new HashSet<int>();
        private bool _fixedPrimed;
        private float _nextPlanAt = -1f;
        private int _pathRotation;
        private int _pathBudget;
        private int _logCount;
        private int _fixedLogCount;
        private int _confirmLogCount;
        private int _swapLogCount;
        private int _errorCount;
        private bool _scopeLogged;
        private float _nextSummaryAt;
        private double _peakPlanMs;

        // Tracks one positive target write from the managed mailbox call until
        // the native commit becomes visible through GetTargetAgent. PreId is the
        // engine target read immediately before the write; because the write is
        // queued through the native mailbox, the engine value normally still
        // reads PreId until a later native AI tick commits it.
        private sealed class PendingWrite
        {
            public Agent Target;
            public float WrittenAt;
            public int PreId;
        }

        // Diagnostics sink: one shared line budget per fight so a long scrum cannot
        // flood the log. Mode 0 off, 1 decisions, 2 full (default), 3 snap.
        internal static class McLog
        {
            internal static int Mode = 2;
            private const int MaxLines = 25000;
            private static int _lines, _dropped;

            internal static void Reset()
            {
                _lines = 0;
                _dropped = 0;
            }

            internal static void Emit(string line)
            {
                try
                {
                    if (_lines >= MaxLines)
                    {
                        if (_dropped++ == 0) CombatAiLog.Log("[MCTX] budget-exhausted: further diagnostics dropped");
                        return;
                    }
                    _lines++;
                    CombatAiLog.Log(line);
                }
                catch (Exception) { }
            }
        }

        private bool _scopeProbeLogged;

        private int _pass;
        private int _pathRejected, _pathErrors;
        private int _pubQueued, _pubWritten, _released, _keptOwned;
        private int _reassertCount;          // per-frame owned-target re-asserts since the last summary
        private int _enforceLogCount;        // bounded [MCHARGE] reassert event log
        private int _forceCount;             // ForceAiBehaviorSelection calls since the last summary
        // Foundation for FSM switch demand: what each fighter could switch to,
        // and a bounded excursion that forces a target for a few seconds.
        private Dictionary<int, ActorSnapshot> _lastSnapshots = new Dictionary<int, ActorSnapshot>();
        private readonly Dictionary<int, (int Target, float Until, float Start)> _excursions =
            new Dictionary<int, (int, float, float)>();
        private float _nextHeartbeat;
        private float _logNow;
        private readonly HashSet<int> _wroteThisPass = new HashSet<int>();
        // research/30: sustained local pressure (victim id -> seconds under
        // 2+ local attackers, decayed) -- the 5s help rule reads this.
        private readonly Dictionary<int, float> _pressuredFor = new Dictionary<int, float>();
        private float _lastPassAt = -1f;
        // research/30: enemies with no other enemy within 3m (scattered contacts).
        private readonly HashSet<int> _loneEnemies = new HashSet<int>();

        private void Pub(string text)
        {
            if (McLog.Mode >= 1) McLog.Emit($"[MCPUB] p={_pass} t={_logNow:F2} {text}");
        }

        private struct PathEntry
        {
            public float Time, Distance;
            public Vec3 ActorPosition, TargetPosition;
            public Agent Actor, Target;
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
            public float ApproachRange;
            public bool Held;
            public bool PendingWrite, InAttack, BackLine;
            public string HeldReason;
            public bool CurrentInMeleeFront;
            public bool CurrentIncoming, CurrentBlocked, PendingNearby;
            public Agent Current;
            public readonly List<ManagedChargeTargetPlanner.Candidate> Raw = new List<ManagedChargeTargetPlanner.Candidate>();
            public readonly List<ManagedChargeTargetPlanner.Candidate> Options = new List<ManagedChargeTargetPlanner.Candidate>();
            public readonly HashSet<int> Validated = new HashSet<int>();

            public bool AllowsIncomingApproach(int target, float distance)
                => distance <= ApproachRange && Validated.Contains(target);
        }

        internal ManagedChargeTargeting() => _active = this;

        internal static bool Owns(Agent agent)
            => agent != null && _active != null && _active._owned.ContainsKey(agent);

        // FULL-BYPASS ARCHITECTURE (user decision 2026-12-09): the native target
        // slot is irrelevant -- behavior never reads it, so we never write it.
        // The matrix (_owned) is the only target registry. Native auto-select is
        // left alone so the engine maintains its own slot (crash invariant: a
        // melee target is never null) while we simply don't care what it holds.
        internal const bool NativeWritesEnabled = false;

        // The managed target matrix: who this agent is assigned to fight.
        internal static bool TryGetMatrixTarget(Agent actor, out Agent target)
        {
            target = null;
            if (actor == null || _active == null) return false;
            if (!_active._owned.TryGetValue(actor, out Agent t) || t == null) return false;
            bool live = false;
            try { live = t.IsActive() && t.Health > 0f; } catch (Exception) { }
            if (!live) return false;
            target = t;
            return true;
        }

        internal static bool TryGetGroupFrame(Agent actor, out ManagedGroupTactics.Frame frame)
        {
            frame = default;
            return actor != null && _active?._frameMission != null && actor.Mission == _active._frameMission
                && actor.Mission.CurrentTime - _active._frameAt <= 1f
                && _active._frontline.Frames.TryGetValue(actor.Index, out frame);
        }

        private static bool GroupLedCharge => CombatAiState.ManagedNativeMarch && CombatAiState.ManagedSuggestCommit
            && !CombatAiState.FixedTargetManaged;

        internal static bool TryGetGroupOrder(Agent actor, out ManagedGroupCoordination.Order order)
        {
            order = default;
            return GroupLedCharge && TryGetGroupFrame(actor, out _)
                && _active._groupOrders.TryGetOrder(actor.Index, out order);
        }

        internal static bool CanCrossGroupSpace(Agent actor, ManagedGroupTactics.Point position, ManagedGroupTactics.Point step)
            => !TryGetGroupOrder(actor, out _) || _active._groupOrders.CanCross(actor.Index, position, step);

        internal static ManagedGroupTactics.Point KeepClearOfGroupFights(Agent actor, ManagedGroupTactics.Point position,
            ManagedGroupTactics.Point direction, float probe, Func<ManagedGroupTactics.Point, bool> terrainAllows,
            IReadOnlyList<ManagedGroupTactics.Point> nearby = null)
        {
            if (!TryGetGroupOrder(actor, out _)) return direction;
            if (nearby != null)
                return _active._groupOrders.KeepClearOfFights(actor.Index, position, direction, probe, terrainAllows, nearby);
            var bodies = new List<ManagedGroupTactics.Point>();
            foreach (Agent other in actor.Mission.Agents)
            {
                if (other == actor || !other.IsHuman || !other.IsActive()) continue;
                Vec2 at = other.Position.AsVec2;
                if ((at - actor.Position.AsVec2).LengthSquared < 4f) bodies.Add(new ManagedGroupTactics.Point(at.x, at.y));
            }
            return _active._groupOrders.KeepClearOfFights(actor.Index, position, direction, probe, terrainAllows, bodies);
        }

        internal static bool IsTargeting(Agent source, Agent victim)
            => TryGetGroupIntent(source, out Agent target) && ReferenceEquals(target, victim);

        private static bool ImminentLocalAttack(Agent actor, Agent foe)
        {
            Vec2 offset = foe.Position.AsVec2 - actor.Position.AsVec2;
            float distance = offset.Length;
            if (distance <= 0.01f) return false;
            Agent.ActionStage stage = foe.GetCurrentActionStage(1);
            bool release = stage == Agent.ActionStage.AttackRelease;
            bool ready = stage == Agent.ActionStage.AttackReady || stage == Agent.ActionStage.AttackQuickReady;
            float aim = Vec2.DotProduct(foe.LookDirection.AsVec2.Normalized(), -offset / distance);
            return ManagedGroupTactics.CanGuard(release, ready, IsTargeting(foe, actor) || foe.IsMainAgent && aim >= 0.75f,
                1f, aim, distance, ReachOf(foe));
        }

        internal static bool IsImmediateThreat(Agent actor, Agent enemy, float distance, float reach)
            => distance <= MathF.Max(MeleeStickMeters, reach * 2f)
                && (IsTargeting(enemy, actor) || (_active != null && actor?.Mission != null
                    && _active._recentHits.TryGetValue(actor, out var hit) && hit.Attacker == enemy
                    && actor.Mission.CurrentTime - hit.Time <= RecentHitSeconds));

        internal static bool HasIncomingApproach(Agent actor, Agent enemy, float distance)
            => CombatAiState.ManagedSuggestCommit && IsTargeting(enemy, actor)
                && _active._lastSnapshots.TryGetValue(actor.Index, out ActorSnapshot snapshot)
                && snapshot.Agent == actor && snapshot.AllowsIncomingApproach(enemy.Index, distance);

        internal static bool IsCoveringAlly(Agent actor, Agent enemy)
            => TryGetGroupFrame(actor, out _) && _active._lastSnapshots.TryGetValue(actor.Index, out ActorSnapshot snapshot)
                && snapshot.Options.Exists(c => c.Id == enemy.Index && ManagedSuggestCommit.IsCloseRelief(c));

        internal static bool TryGetGroupIntent(Agent source, out Agent target)
        {
            target = null;
            if (source?.Mission == null || _active == null) return false;
            if (AgentInManagedScope(source, source.Mission))
                return TryGetMatrixTarget(source, out target);
            if (source.Mission != _active._frameMission || source.Mission.CurrentTime - _active._frameAt > 1f)
                return false;
            return _active._sampledIntents.TryGetValue(source, out target) && target.IsActive() && target.Health > 0f;
        }

        internal static void ClearFixedPairs()
        {
            if (_active == null) return;
            _active._fixedAssignments.Clear();
            _active._fixedSharedActors.Clear();
            _active._fixedPrimed = false;
            _active._fixedLogCount = 0;
        }

        // Reverse matrix lookup: the indices of managed agents currently assigned
        // to attack victimIndex -- the defense layer reads THIS (not the native
        // slot) to know who is targeting an agent.
        internal static int MatrixAttackersOn(int victimIndex, System.Collections.Generic.List<int> results, int max)
        {
            int n = 0;
            if (_active == null) return 0;
            foreach (KeyValuePair<Agent, Agent> pair in _active._owned)
            {
                if (pair.Value == null || pair.Value.Index != victimIndex || pair.Key == null) continue;
                bool live = false;
                try { live = pair.Key.IsActive() && pair.Key.Health > 0f; } catch (Exception) { }
                if (!live) continue;
                if (n < max) results.Add(pair.Key.Index);
                n++;
            }
            return n;
        }

        internal static bool ArenaActive(Mission m)
            => m != null && CombatAiState.OverrideEnabled && CombatAiState.ManagedChargeTargets
                && CombatAiState.ArenaFightActive && CombatAiState.GroupFightMode && CombatAiState.GroupFree
                && GroupLineup.Phase == GroupLineup.Ph.Fight;

        // Which CombatAI.dll is actually loaded, so a log can never be attributed to
        // the wrong build again.
        internal static string BuildStamp()
        {
            // A build identity, not a clock: the module version id changes on every
            // build and cannot be confused with a log timestamp.
            try { return typeof(ManagedChargeTargeting).Assembly.ManifestModule.ModuleVersionId.ToString("N").Substring(0, 8); }
            catch (Exception) { return "?"; }
        }

        // Either managed scope: arena group fight or a field Charge. The FSM drive
        // uses this so a custom battle runs the same behaviour as the arena.
        internal static bool ManagedScope(Mission m) => ArenaActive(m) || FieldActive(m);

        private static bool FieldActive(Mission m)
        {
            // Any field battle, including a custom battle (whose MissionMode is not
            // Battle). Arena rounds are excluded by IsFieldBattle/ArenaFightActive.
            if (m == null || !CombatAiState.OverrideEnabled || !CombatAiState.ManagedChargeTargets
                // A custom battle is MissionMode.Battle but not IsFieldBattle, so
                // accept either: any battle mission that is not arena/naval/duel.
                || !(m.Mode == MissionMode.Battle || m.IsFieldBattle)
                || m.IsNavalBattle || CombatAiState.ArenaFightActive) return false;
            // GroupFightMode/GroupFree are SET BY US for a managed field battle (the
            // FSM drive needs them), so they must not exclude the mission here.
            // Arena rounds are handled by ArenaActive before this is consulted.
            return !(CombatAiState.DuelMode || CombatAiState.SparMode
                || CombatAiState.DuoAttackMode || CombatAiState.LookTestMode || CombatAiState.ContinuousAttackMode
                || CombatAiState.PerfectBlockMode || CombatAiState.FaceFrameMode || CombatAiState.EvadeMode
                || CombatAiState.CavDuelMode || CombatAiState.DefenseOnly || CombatAiState.AngleDodgeMode
                || CombatAiState.LookOnlyMode || CombatAiState.HoldSpinMode || CombatAiState.LockThrashMode
                || CombatAiState.CbTargetMode);
        }

        internal void Forget(Agent agent)
        {
            if (agent == null) return;
            _recentHits.Remove(agent);
            _owned.Remove(agent);
            _issuedAt.Remove(agent);
            _pendingWrites.Remove(agent);
            _fixedAssignments.Remove(agent.Index);
            _fixedSharedActors.Remove(agent.Index);
            ManagedSuggestCommit.Forget(agent.Index);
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
            _recentHits.Clear();
            _pendingWrites.Clear();
            _swaps.Clear();
            _nextPlanAt = -1f;
            _scopeLogged = false;
            _pathRotation = _logCount = _fixedLogCount = _confirmLogCount = _swapLogCount = 0;
            _nextSummaryAt = 0f;
            _peakPlanMs = 0d;
            _errorCount = 0;
            _pass = 0;
            _reassertCount = 0;
            _enforceLogCount = 0;
            _forceCount = 0;
            _nextHeartbeat = 0f;
            _excursions.Clear();
            _lastSnapshots.Clear();
            _wroteThisPass.Clear();
            _fixedAssignments.Clear();
            _fixedSharedActors.Clear();
            _fixedPrimed = false;
            _pressuredFor.Clear();
            _lastPassAt = -1f;
            _loneEnemies.Clear();
            _frontline.Clear();
            _groupOrders.Clear();
            _sampledIntents.Clear();
            _playerFocus.Clear();
            _frameMission = null;
            ManagedSuggestCommit.Reset();
            McLog.Reset();
        }

        internal void ReleaseOutOfScope(Mission mission)
        {
            if (_owned.Count == 0) return;
            bool arena = ArenaActive(mission);
            bool field = !arena && FieldActive(mission);
            if (!arena && !field && !_scopeProbeLogged)

            {

                _scopeProbeLogged = true;

                int teams = 0;

                var seen = new HashSet<int>();

                foreach (Agent a in mission.Agents)

                    if (a != null && a.IsActive() && a.IsHuman && a.Team != null && seen.Add(a.Team.TeamIndex)) teams++;

                CombatAiLog.Log($"[MCSCOPE] not-managed mode={mission.Mode} isFieldBattle={mission.IsFieldBattle} " +

                    $"naval={mission.IsNavalBattle} arenaFight={CombatAiState.ArenaFightActive} teams={teams} " +

                    $"override={CombatAiState.OverrideEnabled} managed={CombatAiState.ManagedChargeTargets} " +

                    $"groupFight={CombatAiState.GroupFightMode} groupFree={CombatAiState.GroupFree} phase={GroupLineup.Phase}");

            }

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
            if (!arena && !field)
            {
                if (_scopeLogged) Reset();
                return;
            }
            if (field)
            {
                // A custom/field battle must behave like the arena: the group FSM
                // drive requires GroupFightMode, GroupFree and the Fight phase.
                CombatAiState.GroupFightMode = true;
                CombatAiState.GroupFree = true;
                if (GroupLineup.Phase != GroupLineup.Ph.Fight) GroupLineup.Phase = GroupLineup.Ph.Fight;
            }
            PollWriteConfirmations(mission);
            float now = mission.CurrentTime;
            // FULL-BYPASS: no per-frame bank enforcement -- nothing reads the bank.
            if (NativeWritesEnabled)
                EnforceOwnedTargets(mission, arena, now);
            if (now < _nextPlanAt) return;
            _nextPlanAt = now + CadenceSeconds;
            try { PlanAndPublish(mission, arena, field, now); }
            catch (Exception ex)
            {
                if (_errorCount < 4)
                {
                    _errorCount++;
                    string where = ex.StackTrace ?? "";
                    int nl = where.IndexOf('\n');
                    CombatAiLog.Log($"[MCHARGE] planner pass failed: {ex.GetType().Name}: {ex.Message} @ {(nl > 0 ? where.Substring(0, nl).Trim() : where)}");
                }
            }
        }

        // Per-frame owned-target enforcement, run every mission tick between the
        // 0.30s planner passes. The native AI keeps re-applying its own pick to
        // the target bank, which silently reverts a committed managed write
        // (ai29: ten peel commits, each reverted within ~0.3s; the peel only
        // stuck when the player closed to melee and native's own evaluation
        // agreed). Re-asserting the owned target here costs one frame per
        // native revert instead of the old skip-then-release cycle (up to 1s of
        // fighting the wrong target per revert). A write already in flight is
        // respected; a dead/invalid owned target is never re-asserted -- the
        // next planner pass reassigns or releases it.
        private void EnforceOwnedTargets(Mission mission, bool arena, float now)
        {
            if (_owned.Count == 0) return;
            foreach (KeyValuePair<Agent, Agent> pair in _owned)
            {
                Agent actor = pair.Key, wanted = pair.Value;
                if (actor == null || wanted == null || actor.Mission != mission) continue;
                if (_pendingWrites.ContainsKey(actor)) continue;
                Agent engine = null;
                try { engine = actor.GetTargetAgent(); } catch (Exception) { }
                if (ReferenceEquals(engine, wanted)) continue;
                if (!IsTargetValid(actor, wanted, mission, arena)) continue;
                try
                {
                    actor.SetTargetAgent(wanted);
                    // NO ForceAiBehaviorSelection here: the ai131 test showed the
                    // per-reassert force IS the war engine -- each force runs a
                    // full native decision, and each decision re-stages the
                    // evaluator's native pick at frame rate. The re-assert write
                    // alone holds the bank; native writers fire only at their own
                    // cadence (repick 0.75-1.0s, decision 0.75-1.75s).
                    _issuedAt[actor] = now;   // release-mismatch measures from the last re-assert
                    _reassertCount++;
                    if (_enforceLogCount < 40)
                    {
                        _enforceLogCount++;
                        CombatAiLog.Log($"[MCHARGE] reassert agent=#{actor.Index} target=#{wanted.Index} " +
                            $"engine=#{(engine != null ? engine.Index : -1)} t={now:F2}");
                    }
                }
                catch (Exception) { }
            }
        }

        internal void RecordMeleeHit(Mission mission, Agent victim, Agent attacker)
        {
            bool arena = ArenaActive(mission);
            if (!arena && !FieldActive(mission)) return;
            if (victim == null || !victim.IsHuman || victim.Team == null
                || attacker == null || attacker.Team == null || !IsTargetValid(victim, attacker, mission, arena)) return;
            if (ManagedSuggestCommit.RecordTemporaryHit(attacker.Index, victim.Index))
                CombatAiLog.Log($"[TEMP-STATS] #{attacker.Index} hit=#{victim.Index} attempts={ManagedSuggestCommit.TemporaryAttempts} successfulHits={ManagedSuggestCommit.TemporarySuccesses}");
            // Revenge targeting is for AI victims only, unlike temp hit accounting.
            if (!victim.IsMainAgent)
                _recentHits[victim] = (attacker, mission.CurrentTime);
        }

        // Per-frame commit watcher, independent of the 0.30s planner cadence.
        // Three outcomes per write: commit (engine shows what we wrote, with
        // the measured mailbox latency), drift (engine moved to a third value
        // before our write landed -- a native/other writer or a late commit of
        // a superseded write), or no-commit (nothing landed within the timeout).
        private void PollWriteConfirmations(Mission mission)
        {
            if (_pendingWrites.Count == 0) return;
            float now = mission.CurrentTime;
            _confirmBuffer.Clear();
            foreach (KeyValuePair<Agent, PendingWrite> pair in _pendingWrites)
            {
                Agent actor = pair.Key;
                PendingWrite pending = pair.Value;
                if (actor == null) { _confirmBuffer.Add(actor); continue; }
                int engineId = -1;
                bool readable = false;
                try
                {
                    if (actor.Mission == mission && actor.IsActive())
                    {
                        Agent engine = actor.GetTargetAgent();
                        engineId = engine != null ? engine.Index : -1;
                        readable = true;
                    }
                }
                catch (Exception) { }
                if (!readable) { _confirmBuffer.Add(actor); continue; }

                int writtenId = pending.Target != null ? pending.Target.Index : -1;
                float elapsed = now - pending.WrittenAt;
                if (engineId == writtenId)
                {
                    ConfirmLog($"[MCHARGE] commit agent=#{actor.Index} target=#{writtenId} pre=#{pending.PreId} after={elapsed:F3}s");
                    _confirmBuffer.Add(actor);
                }
                else if (engineId != pending.PreId)
                {
                    ConfirmLog($"[MCHARGE] drift agent=#{actor.Index} wrote=#{writtenId} pre=#{pending.PreId} engine=#{engineId} after={elapsed:F3}s");
                    _confirmBuffer.Add(actor);
                }
                else if (elapsed >= ConfirmTimeoutSeconds)
                {
                    ConfirmLog($"[MCHARGE] no-commit agent=#{actor.Index} wrote=#{writtenId} pre=#{pending.PreId} engine=#{engineId} after={elapsed:F3}s");
                    _confirmBuffer.Add(actor);
                }
            }
            foreach (Agent actor in _confirmBuffer)
                _pendingWrites.Remove(actor);
        }

        private void ConfirmLog(string line)
        {
            if (_confirmLogCount >= MaxConfirmLogs) return;
            _confirmLogCount++;
            CombatAiLog.Log(line);
        }

        private void PlanAndPublish(Mission mission, bool arena, bool field, float now)
        {
            long started = Stopwatch.GetTimestamp();
            _pass++;
            _logNow = now;
            _wroteThisPass.Clear();
            _pubQueued = _pubWritten = _released = _keptOwned = 0;
            ManagedChargeTargetPlanner.Tracing = McLog.Mode >= 1;
            if (!_scopeLogged)
            {
                _scopeLogged = true;
                // Managed scope owns the target: kill any FSM/test demand left
                // over from the legacy group FSM so nothing can bias scoring.
                NativeTargetScoring.ClearDemandAll();
                CombatAiLog.Log($"[MCHARGE] scope={(arena ? "arena" : "field")} build={BuildStamp()} " +
                    $"targeting={(CombatAiState.FixedTargetManaged ? "fixed-managed" : CombatAiState.ManagedSuggestCommit ? "suggest" : "legacy-managed")} " +
                    $"movement={(CombatAiState.ManagedNativeMarch ? "frontline-march" : "pair-march")} attacks=group-fsm native-target-writes=off");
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
                    // FULL-BYPASS: who-targets-whom is the MATRIX for managed
                    // agents -- the native slot holds native's own noise picks
                    // (its auto-select keeps running untouched), which made
                    // incoming/CurrentIncoming/pile detection flicker and the
                    // mutual-pair rules oscillate (ai134). Unmanaged agents
                    // keep the native read -- it is legitimate there.
                    if (AgentInManagedScope(agent, mission))
                        _owned.TryGetValue(agent, out target);
                    else
                    {
                        try { target = agent.GetTargetAgent(); } catch (Exception) { }
                    }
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
            bool fixedTargets = CombatAiState.FixedTargetManaged;
            if (fixedTargets)
            {
                MaintainFixedTargets(mission, arena, now, scoped, agentById);
                foreach (Agent agent in scoped)
                    targets[agent] = _owned.TryGetValue(agent, out Agent fixedTarget) ? fixedTarget : null;
            }
            SampleGroupContext(mission, arena, now, targets, samples, targetPoolByTeam, scoped);
            Dictionary<Agent, int> pressure = CountLocalAttackers(targets, samples, arena, out HashSet<Agent> closeMelee);
            // research/30: time-weighted sustained pressure (2+ local attackers
            // held for >= 5s) feeds the commitment help rule.
            float passDt = _lastPassAt < 0f ? 0f : MathF.Max(0f, now - _lastPassAt);
            _lastPassAt = now;
            if (passDt > 0f)
            {
                var decayKeys = new List<int>(_pressuredFor.Keys);
                foreach (int id in decayKeys)
                {
                    bool stillPressed = agentById.TryGetValue(id, out Agent pa)
                        && pressure.TryGetValue(pa, out int pc) && pc >= 2;
                    if (stillPressed) continue;
                    float v = _pressuredFor[id] - passDt * 0.5f;
                    if (v <= 0f) _pressuredFor.Remove(id); else _pressuredFor[id] = v;
                }
                foreach (KeyValuePair<Agent, int> kv in pressure)
                {
                    if (kv.Value < 2) continue;
                    _pressuredFor[kv.Key.Index] = (_pressuredFor.TryGetValue(kv.Key.Index, out float oldP) ? oldP : 0f) + passDt;
                }
            }
            // research/30: scattered contacts -- enemies with no other enemy
            // within 3m are tagged lone for the suggestion layer.
            _loneEnemies.Clear();
            foreach (KeyValuePair<int, List<AgentSample>> lonePool in targetPoolByTeam)
            {
                List<AgentSample> pool = lonePool.Value;
                for (int la = 0; la < pool.Count; la++)
                {
                    bool lone = true;
                    for (int lb = 0; lb < pool.Count; lb++)
                    {
                        if (la == lb) continue;
                        if ((pool[la].Position.AsVec2 - pool[lb].Position.AsVec2).LengthSquared <= 9f) { lone = false; break; }
                    }
                    if (lone) _loneEnemies.Add(pool[la].Id);
                }
            }
            // Enemies currently attacking an ally who is under two or more local
            // threats: these are the help candidates, considered out to 20 m.
            var pressuredAllyHint = new HashSet<int>();
            foreach (KeyValuePair<Agent, Agent> pair in targets)
            {
                Agent attacker = pair.Key, victim = pair.Value;
                if (victim == null || attacker.Team == null || victim.Team == null || attacker.Team == victim.Team) continue;
                if (pressure.TryGetValue(victim, out int n) && n >= 2) pressuredAllyHint.Add(attacker.Index);
            }

            // Team line: centroid + average facing, so a fighter knows whether it is
            // in the back rank and a candidate knows whether it needs a flank run.
            var lineCentre = new Dictionary<int, Vec2>();
            var lineFacing = new Dictionary<int, Vec2>();
            var lineCount = new Dictionary<int, int>();
            foreach (Agent agent in scoped)
            {
                if (!samples.TryGetValue(agent, out AgentSample s3)) continue;
                int team = agent.Team.TeamIndex;
                lineCentre[team] = (lineCentre.TryGetValue(team, out Vec2 c3) ? c3 : Vec2.Zero) + s3.Position.AsVec2;
                lineCount[team] = lineCount.TryGetValue(team, out int n3) ? n3 + 1 : 1;
                Vec2 h3 = HeadingFor(agent, arena);
                if (h3.LengthSquared > 0.0001f)
                    lineFacing[team] = (lineFacing.TryGetValue(team, out Vec2 f3) ? f3 : Vec2.Zero) + h3.Normalized();
            }
            foreach (int team in lineCount.Keys)
            {
                if (lineCount[team] > 0) lineCentre[team] = lineCentre[team] * (1f / lineCount[team]);
                if (lineFacing.TryGetValue(team, out Vec2 f4) && f4.LengthSquared > 0.0001f)
                    lineFacing[team] = f4.Normalized();
            }
            List<FightPair> fightPairs = CollectFightPairs(targets, samples);
            var pileTargets = new HashSet<int>();
            var claimCount = new Dictionary<int, int>();
            foreach (KeyValuePair<Agent, Agent> claim in targets)
            {
                Agent agent = claim.Key, t = claim.Value;
                if (t == null || agent.Team == null || !agent.IsHuman || agent.HasMount
                    || (arena && !CombatAiState.ArenaRoster.Contains(agent.Index))) continue;
                if (!IsTargetValid(agent, t, mission, arena)) continue;
                claimCount[t.Index] = claimCount.TryGetValue(t.Index, out int c) ? c + 1 : 1;
                int primary = ManagedSuggestCommit.CommittedTarget(agent.Index, t.Index);
                if (primary != t.Index)
                    claimCount[primary] = claimCount.TryGetValue(primary, out int held) ? held + 1 : 1;
            }
            foreach (KeyValuePair<int, int> claim in claimCount)
                if (claim.Value >= 2) pileTargets.Add(claim.Key);

            Dictionary<int, ActorSnapshot> snapshots = new Dictionary<int, ActorSnapshot>();
            Dictionary<int, List<ActorSnapshot>> teams = new Dictionary<int, List<ActorSnapshot>>();
            var ordered = new List<ActorSnapshot>(scoped.Count);
            foreach (Agent agent in scoped)
            {
                ActorSnapshot snapshot = BuildSnapshot(agent, mission, arena, now, targets, samples, targetPoolByTeam, pressure,
                    closeMelee, pileTargets, pressuredAllyHint, fightPairs, lineCentre, lineFacing);
                if (snapshot == null) continue;
                ordered.Add(snapshot);
                snapshots[snapshot.Id] = snapshot;
                if (!teams.TryGetValue(snapshot.Team, out List<ActorSnapshot> members))
                    teams[snapshot.Team] = members = new List<ActorSnapshot>();
                members.Add(snapshot);
            }
            int pathQueries = fixedTargets ? 0 : ValidateCandidates(ordered, agentById, now, arena);
            _lastSnapshots = snapshots;
            Dictionary<int, Dictionary<int, int>> externalByTeam = ExternalClaims(mission, targets, snapshots);
            foreach (ActorSnapshot snapshot in ordered)
            {
                externalByTeam.TryGetValue(snapshot.Team, out Dictionary<int, int> external);
                snapshot.ApproachRange = ManagedSuggestCommit.IncomingApproachRange(snapshot.Options, external);
            }

            var allPublications = new List<Publication>();
            var desiredByActor = new Dictionary<int, int>();
            var approachSavings = new Dictionary<int, float>();
            var roster = new List<ManagedChargeTargetPlanner.Fighter>(ordered.Count);
            var fightersByTeam = new Dictionary<int, ManagedChargeTargetPlanner.Fighter[]>();
            var commitmentContext = new ManagedSuggestCommit.CombatContext
            {
                StabilizeGroupOpening = GroupLedCharge,
                IsLive = id => agentById.TryGetValue(id, out Agent live) && live != null,
                HoldsBlock = id => agentById.TryGetValue(id, out Agent candidate)
                    && (candidate.GetCurrentActionStage(1) == Agent.ActionStage.Defend
                        || candidate.GetCurrentActionStage(1) == Agent.ActionStage.DefendParry),
                CanAttack = (actorId, targetId) => agentById.TryGetValue(actorId, out Agent actor)
                    && agentById.TryGetValue(targetId, out Agent victim)
                    && mission.GetMissionBehavior<CombatAiMissionBehavior>()?.CanTakeTemporaryAttack(actor, victim) == true,
                CanSwitchTo = (actorId, targetId) => agentById.TryGetValue(actorId, out Agent actor)
                    && agentById.TryGetValue(targetId, out Agent victim)
                    && mission.GetMissionBehavior<CombatAiMissionBehavior>()?.CanAimTemporaryAttack(actor, victim) == true,
                AtFrontContact = id => _frontline.Frames.TryGetValue(id, out var frame) && frame.Contact,
                RepositioningUnderPressure = id => GroupLedCharge && agentById.TryGetValue(id, out Agent actor)
                    && mission.GetMissionBehavior<CombatAiMissionBehavior>()?.RepositioningUnderPressure(actor) == true,
                Imminent = (actorId, targetId) => GroupLedCharge && agentById.TryGetValue(actorId, out Agent actor)
                    && agentById.TryGetValue(targetId, out Agent foe) && ImminentLocalAttack(actor, foe),
                ReleaseRisk = (actorId, targetId) => GroupLedCharge && agentById.TryGetValue(actorId, out Agent actor)
                    && agentById.TryGetValue(targetId, out Agent foe)
                    ? mission.GetMissionBehavior<CombatAiMissionBehavior>()?.ReleaseExposure(actor, foe, ReachOf(actor)) ?? 0f : 0f,
                LineFit = GroupLedCharge ? _groupOrders.LineFit : (Func<int, int, int>)null,
                Exposed = (actorId, targetId) =>
                {
                    if (!agentById.TryGetValue(actorId, out Agent actor)
                        || !agentById.TryGetValue(targetId, out Agent foe)) return false;
                    Agent.ActionStage stage = foe.GetCurrentActionStage(1);
                    return ManagedGroupTactics.Opening(
                        stage == Agent.ActionStage.Defend || stage == Agent.ActionStage.DefendParry,
                        stage == Agent.ActionStage.AttackReady || stage == Agent.ActionStage.AttackQuickReady
                            || stage == Agent.ActionStage.AttackRelease,
                        targets.TryGetValue(foe, out Agent busyWith) && busyWith == actor,
                        Vec2.DotProduct(foe.LookDirection.AsVec2.Normalized(),
                            (actor.Position.AsVec2 - foe.Position.AsVec2).Normalized()));
                },
                Log = line => { if (McLog.Mode >= 1) McLog.Emit(line); },
                AllyOn = (actorId, targetId) =>
                {
                    if (!agentById.TryGetValue(actorId, out Agent actor)
                        || !agentById.TryGetValue(targetId, out Agent foe)) return false;
                    foreach (KeyValuePair<Agent, Agent> pair in targets)
                    {
                        Agent ally = pair.Key;
                        if (pair.Value == foe && ally != actor && ally.Team == actor.Team && ally.IsActive()
                            && (ally.Position.AsVec2 - foe.Position.AsVec2).Length
                                <= ManagedGroupTactics.GroupStartReach * ReachOf(ally))
                            return true;
                    }
                    return false;
                }
            };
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
                        Team = snapshot.Team,
                        Reach = snapshot.Reach,
                        Current = snapshot.Current != null ? snapshot.Current.Index : -1,
                        Held = snapshot.Held,
                        BackLine = snapshot.BackLine,
                        PendingWrite = snapshot.PendingWrite,
                        HeldReason = snapshot.HeldReason,
                        CurrentInMeleeFront = snapshot.CurrentInMeleeFront,
                        CurrentIncoming = snapshot.CurrentIncoming,
                        CurrentBlocked = snapshot.CurrentBlocked,
                        PendingNearby = snapshot.PendingNearby,
                        HoldTarget = _owned.TryGetValue(snapshot.Agent, out Agent ownedTarget) && ownedTarget != null
                            ? ownedTarget.Index : -1,
                        HoldAge = _issuedAt.TryGetValue(snapshot.Agent, out float issued) ? now - issued : float.MaxValue,
                        Options = snapshot.Options.ToArray()
                    };
                    roster.Add(fighters[i]);
                }
                fightersByTeam.Add(teamPair.Key, fighters);
            }
            List<string> snapLines = null;
            if (McLog.Mode >= 2)
            {
                snapLines = new List<string>(roster.Count + 1);
                snapLines.Add($"[MCSNAP] p={_pass} t={now:F2} claims={ManagedChargeTargetPlanner.FormatClaims(externalByTeam)}");
                foreach (ManagedChargeTargetPlanner.Fighter f in roster)
                    snapLines.Add($"[MCSNAP] p={_pass} " + ManagedChargeTargetPlanner.FormatFighter(f));
            }
            if (fixedTargets)
            {
                foreach (ManagedChargeTargetPlanner.Fighter fighter in roster)
                {
                    if (_fixedAssignments.TryGetValue(fighter.Id, out int fixedTarget))
                    {
                        desiredByActor[fighter.Id] = fixedTarget;
                        fighter.Why = _fixedSharedActors.Contains(fighter.Id) ? "fixed:shared" : "fixed:unique";
                    }
                    else
                    {
                        desiredByActor[fighter.Id] = -1;
                        fighter.Why = "fixed:idle";
                    }
                }
                double fixedPassMs = (Stopwatch.GetTimestamp() - started) * 1000d / Stopwatch.Frequency;
                try
                {
                    LogPass(arena, now, ordered, targets, samples, agentById, roster, desiredByActor, claimCount,
                        targetPoolByTeam, pathQueries, 0, fixedPassMs, snapLines);
                }
                catch (Exception ex)
                {
                    if (_errorCount < 8)
                    {
                        _errorCount++;
                        CombatAiLog.Log($"[MCTX] diagnostics failed: {ex.GetType().Name}: {ex.Message}");
                    }
                }
                FinishManagedPass(now, ordered, snapshots, externalByTeam, pathQueries, fixedPassMs);
                return;
            }
            List<ManagedChargeTargetPlanner.JointPlan> joints;
            if (CombatAiState.ManagedSuggestCommit)
            {
                // research/30: the commitment layer replaces the planner's
                // enforced assignment + joint/exchange machinery; arbitration
                // resolves duplicate claims instead.
                joints = new List<ManagedChargeTargetPlanner.JointPlan>();
            }
            else
            {
                ManagedChargeTargetPlanner.SeedOpenings(roster, externalByTeam);
                joints = ManagedChargeTargetPlanner.PlanJoint(roster.ToArray(), externalByTeam, _swaps, now);
            }
            ApplyExcursions(roster, now);
            _swaps.Prune(now);
            if (McLog.Mode >= 2)
                for (int g = 0; g < joints.Count; g++)
                    McLog.Emit($"[MCJOINT] p={_pass} t={now:F2} g={g} ids={string.Join(",", joints[g].AllIds)} " +
                        $"targets={string.Join(",", joints[g].AllTargets)} moved={string.Join(",", joints[g].Ids)} " +
                        $"saving={joints[g].Saving:F2}");
            foreach (KeyValuePair<int, List<ActorSnapshot>> teamPair in teams)
            {
                externalByTeam.TryGetValue(teamPair.Key, out Dictionary<int, int> external);
                int[] picks;
                if (CombatAiState.ManagedSuggestCommit)
                {
                    Agent player = mission.MainAgent;
                    int playerFight = GroupLedCharge && player?.Team?.TeamIndex == teamPair.Key
                        && targets.TryGetValue(player, out Agent foe) && foe != null
                        && (player.Position.AsVec2 - foe.Position.AsVec2).Length <= 1.05f * ReachOf(player)
                        ? foe.Index : -1;
                    picks = ManagedSuggestCommit.Commit(fightersByTeam[teamPair.Key],
                        external ?? new Dictionary<int, int>(), _pressuredFor, _loneEnemies, now,
                        commitmentContext, StruckSince, playerFight);
                }
                else
                {
                    picks = ManagedChargeTargetPlanner.Plan(fightersByTeam[teamPair.Key],
                        external ?? new Dictionary<int, int>(), _swaps, now, recordSwaps: false, approachSavings: approachSavings);
                }
                CollectTeamPlan(mission, arena, teamPair.Value, picks, agentById, allPublications, desiredByActor);
            }
            for (int g = 0; g < joints.Count; g++)
            {
                ManagedChargeTargetPlanner.JointPlan joint = joints[g];
                int[] ids = joint.Ids;
                int key = JointKeyBase + g;
                // A member that ALREADY holds its joint target needs no write. It is
                // satisfied, not missing. Requiring a publication from it dropped
                // every group whose other half was already correct - which is why a
                // mutual pair could never be completed live.
                List<string> missing = ManagedChargeTargetPlanner.MissingJointMembers(joint,
                    id => allPublications.Exists(p => p.Snapshot.Id == id),
                    id =>
                    {
                        if (!snapshots.TryGetValue(id, out ActorSnapshot member) || member.Agent == null) return -1;
                        // FULL-BYPASS: "already satisfied" means the MATRIX already
                        // holds the joint target. The engine slot carries native's
                        // parallel noise picks and says nothing about managed
                        // ownership -- reading it here counted every already-correct
                        // member as missing and dropped the whole joint group
                        // (skipped:group-incomplete), which strangled coordinated
                        // exchanges. Matrix first, engine slot only as the legacy
                        // fallback for agents with no managed assignment.
                        if (_owned.TryGetValue(member.Agent, out Agent ownedNow) && ownedNow != null) return ownedNow.Index;
                        try
                        {
                            Agent engine = member.Agent.GetTargetAgent();
                            return engine != null ? engine.Index : -1;
                        }
                        catch (Exception) { return -1; }
                    });
                if (missing.Count > 0)
                {
                    Pub($"joint#{g} members={string.Join(",", joint.AllIds)} skipped:group-incomplete missing={string.Join(",", missing)} (see skipped:* lines of the same pass for each missing member)");
                    allPublications.RemoveAll(p => Array.IndexOf(ids, p.Snapshot.Id) >= 0);
                    continue;
                }
                for (int p = 0; p < allPublications.Count; p++)
                {
                    if (Array.IndexOf(ids, allPublications[p].Snapshot.Id) < 0) continue;
                    Publication tagged = allPublications[p];
                    tagged.PairKey = key;
                    allPublications[p] = tagged;
                }
            }
            PublishCollectedPlans(mission, arena, field, now, allPublications, desiredByActor, snapshots, approachSavings);
            if (CombatAiState.ManagedSuggestCommit)
            {
                int previousAttempts = ManagedSuggestCommit.TemporaryAttempts;
                foreach (ActorSnapshot snapshot in ordered)
                    ManagedSuggestCommit.ConfirmPublished(snapshot.Id,
                        _owned.TryGetValue(snapshot.Agent, out Agent published) ? published.Index : -1, now);
                if (previousAttempts != ManagedSuggestCommit.TemporaryAttempts)
                    CombatAiLog.Log($"[TEMP-STATS] t={now:F2} attempts={ManagedSuggestCommit.TemporaryAttempts} successfulHits={ManagedSuggestCommit.TemporarySuccesses}");
            }
            double passMs = (Stopwatch.GetTimestamp() - started) * 1000d / Stopwatch.Frequency;
            try
            {
                LogPass(arena, now, ordered, targets, samples, agentById, roster, desiredByActor, claimCount,
                    targetPoolByTeam, pathQueries, joints.Count, passMs, snapLines);
            }
            catch (Exception ex)
            {
                if (_errorCount < 8)
                {
                    _errorCount++;
                    CombatAiLog.Log($"[MCTX] diagnostics failed: {ex.GetType().Name}: {ex.Message}");
                }
            }
            FinishManagedPass(now, ordered, snapshots, externalByTeam, pathQueries, passMs);
        }

        private void FinishManagedPass(float now, List<ActorSnapshot> ordered,
            Dictionary<int, ActorSnapshot> snapshots, Dictionary<int, Dictionary<int, int>> externalByTeam,
            int pathQueries, double passMs)
        {
            _peakPlanMs = Math.Max(_peakPlanMs, passMs);
            if (now >= _nextSummaryAt)
            {
                _nextSummaryAt = now + 3f;
                int pending = 0, empty = 0, mutual = 0, maxClaim = 0;
                var coverage = new Dictionary<(int Team, int Target), int>();
                foreach (ActorSnapshot actor in ordered)
                {
                    if (actor.PendingNearby) pending++;
                    if (actor.Current == null && actor.Options.Count == 0) empty++;
                    if (actor.Current == null) continue;
                    if (snapshots.TryGetValue(actor.Current.Index, out ActorSnapshot other) && other.Current == actor.Agent)
                        mutual++;
                    var claim = (actor.Team, actor.Current.Index);
                    int count = coverage.TryGetValue(claim, out int oldCount) ? oldCount + 1 : 1;
                    coverage[claim] = count;
                    maxClaim = Math.Max(maxClaim, count);
                }
                int peelReady = 0;
                foreach (ActorSnapshot actor in ordered)
                {
                    if (actor.Held || actor.Current == null) continue;
                    externalByTeam.TryGetValue(actor.Team, out Dictionary<int, int> external);
                    if (!coverage.TryGetValue((actor.Team, actor.Current.Index), out int scopedClaim)
                        || scopedClaim + (external != null && external.TryGetValue(actor.Current.Index, out int externalClaim)
                            ? externalClaim : 0) < 2) continue;
                    foreach (Candidate c in actor.Options)
                    {
                        if (!PeelRelief(c) || coverage.ContainsKey((actor.Team, c.Id))
                            || (external != null && external.ContainsKey(c.Id))) continue;
                        peelReady++;
                        break;
                    }
                }
                CombatAiLog.Log($"[MCHARGE] coverage scoped={ordered.Count} owned={_owned.Count} pending-nearby={pending} no-local-target={empty} path-queries={pathQueries} mutual-pairs={mutual / 2} max-scoped-claim={maxClaim} peel-ready={peelReady} reasserts={_reassertCount} forces={_forceCount} peak-plan-ms={_peakPlanMs:F1}");
                _reassertCount = 0;
                _forceCount = 0;
                _peakPlanMs = 0d;
            }
        }

        private void MaintainFixedTargets(Mission mission, bool arena, float now, List<Agent> scoped,
            Dictionary<int, Agent> agentById)
        {
            var actors = new Dictionary<int, Agent>(scoped.Count);
            foreach (Agent actor in scoped)
                if (actor != null) actors[actor.Index] = actor;

            var stale = new List<int>();
            foreach (KeyValuePair<int, int> pair in _fixedAssignments)
            {
                if (!actors.TryGetValue(pair.Key, out Agent actor)
                    || !agentById.TryGetValue(pair.Value, out Agent target)
                    || !IsFixedTargetValid(actor, target, mission, arena))
                    stale.Add(pair.Key);
            }
            foreach (int id in stale)
            {
                _fixedAssignments.Remove(id);
                _fixedSharedActors.Remove(id);
            }

            var entities = new List<Agent>();
            foreach (Agent candidate in agentById.Values)
                if (FixedTargetEntity(candidate, mission, arena)) entities.Add(candidate);
            entities.Sort((x, y) => x.Index.CompareTo(y.Index));
            HashSet<int> busy = FixedBusySet();

            foreach (Agent actor in scoped)
            {
                if (_fixedAssignments.ContainsKey(actor.Index)) continue;
                int claimant = FindSingleFixedClaimant(actor.Index, out bool claimantShared);
                if (claimant < 0 || !agentById.TryGetValue(claimant, out Agent claimantAgent)
                    || !IsFixedTargetValid(actor, claimantAgent, mission, arena)) continue;
                _fixedAssignments[actor.Index] = claimant;
                _fixedSharedActors.Remove(actor.Index);
                if (claimantShared) _fixedSharedActors.Remove(claimant);
                busy.Add(actor.Index);
                busy.Add(claimant);
            }

            Agent player = mission.MainAgent;
            if (player != null && FixedTargetEntity(player, mission, arena) && !busy.Contains(player.Index))
            {
                Agent playerPartner = null;
                float bestPlayerD2 = float.MaxValue;
                foreach (Agent actor in scoped)
                {
                    if (_fixedAssignments.ContainsKey(actor.Index) || busy.Contains(actor.Index)
                        || !IsFixedTargetValid(actor, player, mission, arena)) continue;
                    float d2 = (player.Position.AsVec2 - actor.Position.AsVec2).LengthSquared;
                    if (playerPartner == null || d2 < bestPlayerD2 - 0.0001f
                        || (MathF.Abs(d2 - bestPlayerD2) <= 0.0001f && actor.Index < playerPartner.Index))
                    {
                        bestPlayerD2 = d2;
                        playerPartner = actor;
                    }
                }
                if (playerPartner != null)
                    AssignFixedPair(playerPartner, player, false, actors, busy);
            }

            foreach (Agent actor in scoped)
            {
                if (_fixedAssignments.ContainsKey(actor.Index)) continue;
                Agent chosen = FindNearestFixedTarget(actor, entities, busy, mission, arena,
                    unpairedOnly: true, excludePlayer: false);
                bool shared = false;
                if (chosen == null)
                {
                    chosen = FindNearestFixedTarget(actor, entities, busy, mission, arena,
                        unpairedOnly: false, excludePlayer: true);
                    shared = chosen != null;
                }
                if (chosen != null)
                    AssignFixedPair(actor, chosen, shared, actors, busy);
            }

            bool firstGeneration = !_fixedPrimed;
            _fixedPrimed = true;
            foreach (Agent actor in scoped)
            {
                Agent desired = null;
                if (_fixedAssignments.TryGetValue(actor.Index, out int desiredId)
                    && agentById.TryGetValue(desiredId, out Agent resolved)
                    && IsFixedTargetValid(actor, resolved, mission, arena))
                    desired = resolved;

                if (desired == null)
                {
                    if (_owned.ContainsKey(actor))
                    {
                        ReleaseOwned(actor);
                        _released++;
                        Pub($"#{actor.Index} fixed-target released:no-pair");
                    }
                    continue;
                }

                if (_owned.TryGetValue(actor, out Agent existing) && ReferenceEquals(existing, desired))
                {
                    _keptOwned++;
                    continue;
                }

                _pubQueued++;
                _owned[actor] = desired;
                _issuedAt[actor] = now;
                _pubWritten++;
                _wroteThisPass.Add(actor.Index);
                string kind = desired.IsMainAgent ? "player" : _fixedSharedActors.Contains(actor.Index) ? "shared" : "unique";
                Pub($"#{actor.Index} fixed-target=#{desired.Index} kind={kind}");
                if (_fixedLogCount < MaxPublicationLogs)
                {
                    _fixedLogCount++;
                    CombatAiLog.Log($"[MCHARGE] fixed agent=#{actor.Index} matrix=#{desired.Index} kind={kind} team={(actor.Team != null ? actor.Team.TeamIndex : -1)}");
                }
            }

            if (firstGeneration)
                CombatAiLog.Log($"[MCHARGE] fixed-generation build={BuildStamp()} scoped={scoped.Count} assignments={_fixedAssignments.Count} shared={_fixedSharedActors.Count} player={(player != null ? player.Index : -1)}");
        }

        private HashSet<int> FixedBusySet()
        {
            var busy = new HashSet<int>();
            foreach (KeyValuePair<int, int> pair in _fixedAssignments)
            {
                busy.Add(pair.Key);
                busy.Add(pair.Value);
            }
            return busy;
        }

        private int FindSingleFixedClaimant(int targetId, out bool shared)
        {
            shared = false;
            int found = -1;
            foreach (KeyValuePair<int, int> pair in _fixedAssignments)
            {
                if (pair.Value != targetId) continue;
                if (found >= 0)
                {
                    shared = false;
                    return -1;
                }
                found = pair.Key;
                shared = _fixedSharedActors.Contains(pair.Key);
            }
            return found;
        }

        private void AssignFixedPair(Agent actor, Agent target, bool shared, Dictionary<int, Agent> actors, HashSet<int> busy)
        {
            _fixedAssignments[actor.Index] = target.Index;
            if (shared) _fixedSharedActors.Add(actor.Index);
            else _fixedSharedActors.Remove(actor.Index);
            if (!shared && actors.TryGetValue(target.Index, out Agent reciprocal) && !_fixedAssignments.ContainsKey(target.Index))
            {
                _fixedAssignments[target.Index] = actor.Index;
                _fixedSharedActors.Remove(target.Index);
            }
            busy.Add(actor.Index);
            busy.Add(target.Index);
        }

        private static Agent FindNearestFixedTarget(Agent actor, List<Agent> entities, HashSet<int> busy,
            Mission mission, bool arena, bool unpairedOnly, bool excludePlayer)
        {
            Agent best = null;
            float bestD2 = float.MaxValue;
            Vec2 pos = actor.Position.AsVec2;
            foreach (Agent target in entities)
            {
                if (target == null || target == actor) continue;
                if (excludePlayer && target.IsMainAgent) continue;
                if (unpairedOnly && busy.Contains(target.Index)) continue;
                if (!IsFixedTargetValid(actor, target, mission, arena)) continue;
                if (!target.IsMainAgent && !IsFixedTargetValid(target, actor, mission, arena)) continue;
                float d2 = (target.Position.AsVec2 - pos).LengthSquared;
                if (best == null || d2 < bestD2 - 0.0001f
                    || (MathF.Abs(d2 - bestD2) <= 0.0001f && target.Index < best.Index))
                {
                    bestD2 = d2;
                    best = target;
                }
            }
            return best;
        }

        private static bool FixedTargetEntity(Agent agent, Mission mission, bool arena)
        {
            if (agent == null || agent.Mission != mission || !agent.IsActive() || agent.Health <= 0f
                || !agent.IsHuman || agent.HasMount) return false;
            return !arena || agent.IsMainAgent || CombatAiState.ArenaRoster.Contains(agent.Index);
        }

        private static bool IsFixedTargetValid(Agent actor, Agent target, Mission mission, bool arena)
        {
            if (target != null && target.IsMainAgent)
            {
                if (actor == null || target.Mission != mission || !target.IsActive() || target.Health <= 0f
                    || !target.IsHuman || target.HasMount) return false;
                bool hostilePlayer;
                try { hostilePlayer = actor.IsEnemyOf(target); }
                catch (Exception) { return false; }
                return hostilePlayer;
            }
            return IsTargetValid(actor, target, mission, arena);
        }

        private static string Num(float v) => v.ToString("F1", System.Globalization.CultureInfo.InvariantCulture);

        private static string StageOf(Agent agent)
        {
            try { return $"{agent.GetCurrentActionStage(1)}/{agent.GetCurrentActionType(1)}"; }
            catch (Exception) { return "?"; }
        }

        private void LogPass(bool arena, float now, List<ActorSnapshot> ordered, Dictionary<Agent, Agent> targets,
            Dictionary<Agent, AgentSample> samples, Dictionary<int, Agent> agentById,
            List<ManagedChargeTargetPlanner.Fighter> roster, Dictionary<int, int> desiredByActor,
            Dictionary<int, int> claimCount, Dictionary<int, List<AgentSample>> pool, int pathQueries,
            int jointCount, double passMs, List<string> snapLines)
        {
            if (McLog.Mode < 1) return;
            var fighterById = new Dictionary<int, ManagedChargeTargetPlanner.Fighter>();
            foreach (ManagedChargeTargetPlanner.Fighter f in roster) fighterById[f.Id] = f;
            int TargetId(Agent x) => x != null && targets.TryGetValue(x, out Agent y) && y != null ? y.Index : -1;

            if (_pass == 1)
            {
                var teamCounts = new SortedDictionary<int, int>();
                foreach (ActorSnapshot s in ordered)
                    teamCounts[s.Team] = teamCounts.TryGetValue(s.Team, out int n) ? n + 1 : 1;
                McLog.Emit($"[MCTX] fight-start t={now:F2} arena={(arena ? 1 : 0)} godmode={(CombatAiState.GodMode ? 1 : 0)} " +
                    $"scoped={ordered.Count} teams={string.Join(",", teamCounts)} cadence={CadenceSeconds:F2}s " +
                    $"mode={McLog.Mode} {ManagedChargeTargetPlanner.ConstantsSummary()}");
                McLog.Emit("[MCTX] note: [GRETARGET]/[GROUP] lines come from the legacy engagement map and are NOT applied in managed mode");
            }

            // Front/back line measurement: per team, the centroid and the average
            // facing; a fighter's depth along that facing tells its rank.
            var teamCentre = new Dictionary<int, Vec2>();
            var teamFacing = new Dictionary<int, Vec2>();
            foreach (ActorSnapshot s2 in ordered)
            {
                if (!samples.TryGetValue(s2.Agent, out AgentSample m2)) continue;
                teamCentre.TryGetValue(s2.Team, out Vec2 c);
                teamCentre[s2.Team] = c + m2.Position.AsVec2;
                Vec2 h = HeadingFor(s2.Agent, arena);
                if (h.LengthSquared > 0.0001f)
                {
                    teamFacing.TryGetValue(s2.Team, out Vec2 f);
                    teamFacing[s2.Team] = f + h.Normalized();
                }
            }
            // Copy the keys: writing into a dictionary while enumerating it throws.
            var centreKeys = new List<int>(teamCentre.Keys);
            foreach (int key in centreKeys)
            {
                int n = 0;
                foreach (ActorSnapshot s2 in ordered) if (s2.Team == key) n++;
                if (n > 0) teamCentre[key] = teamCentre[key] * (1f / n);
            }

            bool beat = now >= _nextHeartbeat;
            if (beat) _nextHeartbeat = now + 1f;
            bool anomalyPass = false;
            int mutualAgents = 0, heldAgents = 0, pileAgents = 0, maxPile = 0, changed = 0;
            var heldBy = new SortedDictionary<string, int>();
            var rows = new List<string>();

            foreach (ActorSnapshot s in ordered)
            {
                if (!fighterById.TryGetValue(s.Id, out ManagedChargeTargetPlanner.Fighter f)) continue;
                Agent a = s.Agent;
                if (!samples.TryGetValue(a, out AgentSample me)) continue;
                Vec2 pos = me.Position.AsVec2;
                Agent cur = null;
                targets.TryGetValue(a, out cur);
                int curId = cur != null ? cur.Index : -1;
                int tgtTgt = TargetId(cur);
                bool mutual = curId >= 0 && tgtTgt == a.Index;
                if (mutual) mutualAgents++;
                if (s.Held)
                {
                    heldAgents++;
                    string key = s.HeldReason ?? "unknown";
                    heldBy[key] = heldBy.TryGetValue(key, out int hc) ? hc + 1 : 1;
                }
                int claims = curId >= 0 && claimCount.TryGetValue(curId, out int cc) ? cc : 0;
                if (claims >= 2) { pileAgents++; maxPile = Math.Max(maxPile, claims); }

                var attackers = new List<(float d, Agent e)>();
                foreach (KeyValuePair<Agent, AgentSample> other in samples)
                {
                    Agent e = other.Key;
                    if (e == a || e.Team == a.Team || e.Team == null) continue;
                    if (TargetId(e) != a.Index) continue;
                    float d = (other.Value.Position.AsVec2 - pos).Length;
                    if (d <= MutualPairMeters) attackers.Add((d, e));
                }
                attackers.Sort((x, y) => x.d.CompareTo(y.d));
                bool attackedUnanswered = attackers.Count > 0 && !mutual;

                var freeNear = new List<string>();
                bool pileWithFree = false;
                if (claims >= 2)
                    foreach (KeyValuePair<int, List<AgentSample>> teamPool in pool)
                    {
                        if (teamPool.Key == a.Team.TeamIndex) continue;
                        foreach (AgentSample enemy in teamPool.Value)
                        {
                            if (enemy.Agent == a || enemy.Agent.Team == a.Team || claimCount.ContainsKey(enemy.Id)) continue;
                            float d = (enemy.Position.AsVec2 - pos).Length;
                            if (d > MutualPairMeters) continue;
                            pileWithFree = true;
                            if (freeNear.Count < 3)
                                freeNear.Add($"#{enemy.Id}:{Num(d)}:{(s.Options.Exists(o => o.Id == enemy.Id) ? "inOpts" : "notInOpts")}");
                        }
                    }
                bool anomaly = attackedUnanswered || pileWithFree;
                if (anomaly) anomalyPass = true;

                desiredByActor.TryGetValue(s.Id, out int planned);
                bool wantsChange = planned >= 0 && planned != curId;
                if (wantsChange) changed++;
                bool wrote = _wroteThisPass.Contains(s.Id);
                bool emitRow = McLog.Mode >= 2 && (wantsChange || wrote || anomaly || beat);

                if (emitRow)
                {
                    Vec2 heading = HeadingFor(a, arena);
                    float distance = 0f, front = 0f;
                    if (cur != null && samples.TryGetValue(cur, out AgentSample cs))
                    {
                        Vec2 to = cs.Position.AsVec2 - pos;
                        distance = to.Length;
                        front = distance > 0.001f && heading.LengthSquared > 0.0001f
                            ? Vec2.DotProduct(heading.Normalized(), to / distance) : 0f;
                    }
                    var opts = new List<string>();
                    for (int i = 0; i < s.Options.Count && i < 6; i++)
                    {
                        var c = s.Options[i];
                        opts.Add($"#{c.Id}(d={Num(c.Distance)},f={c.Front:F2},inc={(c.Incoming ? 1 : 0)},xing={c.Crossing},g={c.Grade:F2},lead={Num(c.LeadDistance)})");
                    }
                    var atk = new List<string>();
                    for (int i = 0; i < attackers.Count && i < 4; i++)
                        atk.Add($"#{attackers[i].e.Index}:{Num(attackers[i].d)}:{StageOf(attackers[i].e)}:" +
                            (s.Options.Exists(o => o.Id == attackers[i].e.Index) ? "inOpts" : "notInOpts"));
                    string rejects = f.Rejects != null && f.Rejects.Count > 0 ? string.Join(";", f.Rejects) : "-";
                    string flags = (attackedUnanswered ? "ATTACKED-UNANSWERED " : "") + (pileWithFree ? "PILE-WITH-FREE-ENEMY " : "");
                    string hold = f.HoldAge >= float.MaxValue / 2f ? "-" : f.HoldAge.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
                    float depth = 0f;
                    if (teamCentre.TryGetValue(s.Team, out Vec2 centre) && teamFacing.TryGetValue(s.Team, out Vec2 facing)
                        && facing.LengthSquared > 0.0001f)
                        depth = Vec2.DotProduct(pos - centre, facing.Normalized());
                    rows.Add($"[MCAG] p={_pass} t={now:F2} #{a.Index} team={s.Team} pos=({pos.x:F1},{pos.y:F1}) " +
                        $"spd={me.Velocity.AsVec2.Length:F1} stage={StageOf(a)} tgt=#{curId} d={Num(distance)} front={front:F2} " +
                        $"melee={(s.CurrentInMeleeFront ? 1 : 0)} tgtTgt=#{tgtTgt} mutual={(mutual ? 1 : 0)} pile={claims} " +
                        $"atkrs=[{(atk.Count > 0 ? string.Join(",", atk) : "-")}] freeNear=[{(freeNear.Count > 0 ? string.Join(",", freeNear) : "-")}] " +
                        $"owned={(_owned.ContainsKey(a) ? 1 : 0)} held={(s.Held ? (s.HeldReason ?? "?") : "none")} holdAge={hold} " +
                        $"raw={s.Raw.Count} valid={s.Options.Count} opts=[{string.Join(" ", opts)}] " +
                        $"depth={depth:F1} jp=#{(f.JointPick >= 0 ? f.JointPick.ToString() : "-")} planned=#{planned} wrote={(wrote ? 1 : 0)} " +
                        $"{flags}why={f.Why ?? "-"} rejects=[{rejects}]");
                }

                if (McLog.Mode >= 1 && (wantsChange || (anomaly && f.Rejects != null && f.Rejects.Count > 0)))
                    McLog.Emit($"[MCWHY] p={_pass} t={now:F2} #{a.Index} cur=#{curId} plan=#{planned} wrote={(wrote ? 1 : 0)} " +
                        $"why={f.Why ?? "-"} rejects=[{(f.Rejects != null ? string.Join(";", f.Rejects) : "-")}]");
            }

            string heldText = heldBy.Count == 0 ? "-" : string.Join(",", System.Linq.Enumerable.Select(heldBy, kv => $"{kv.Key}:{kv.Value}"));
            McLog.Emit($"[MCPASS] p={_pass} t={now:F2} scoped={ordered.Count} mutualAgents={mutualAgents} pileAgents={pileAgents} " +
                $"maxPile={maxPile} held={heldAgents}({heldText}) pendingWrites={_pendingWrites.Count} owned={_owned.Count} " +
                $"joints={jointCount} wantChange={changed} wrote={_wroteThisPass.Count} anomaly={(anomalyPass ? 1 : 0)} " +
                $"pathQueries={pathQueries} pathRejected={_pathRejected} pathErrors={_pathErrors} " +
                $"pubQueued={_pubQueued} pubWritten={_pubWritten} released={_released} keptOwned={_keptOwned} planMs={passMs:F1}");
            foreach (string row in rows) McLog.Emit(row);
            if (snapLines != null && (McLog.Mode >= 3 || _pass <= 60 || (anomalyPass && (_pass % 10 == 0))))
                foreach (string line in snapLines) McLog.Emit(line);
        }

        // A short, bounded switch: the fighter takes the requested target for a few
        // seconds and then returns to whatever the planner wants. Used by the FSM
        // switch demand; it never overrides a pending write or an attack stage.
        private void ApplyExcursions(List<ManagedChargeTargetPlanner.Fighter> roster, float now)
        {
            if (_excursions.Count == 0) return;
            var expired = new List<int>();
            foreach (KeyValuePair<int, (int Target, float Until, float Start)> entry in _excursions)
            {
                if (now >= entry.Value.Until) { expired.Add(entry.Key); continue; }
                // The excursion is finished as soon as the fighter has actually
                // struck the switch target: from then on the normal rules apply
                // again, including "go back to the enemy that is attacking me".
                Agent self = AgentById(entry.Key), victim = AgentById(entry.Value.Target);
                if (self != null && victim != null && _recentHits.TryGetValue(victim, out var hit)
                    && ReferenceEquals(hit.Attacker, self) && hit.Time >= entry.Value.Start)
                {
                    Pub($"#{entry.Key} excursion=#{entry.Value.Target} completed-by-hit -> normal rules resume");
                    expired.Add(entry.Key);
                    continue;
                }
                ManagedChargeTargetPlanner.Fighter fighter = roster.Find(f => f.Id == entry.Key);
                if (fighter == null || fighter.PendingWrite || fighter.Held)
                {
                    Pub($"#{entry.Key} excursion=#{entry.Value.Target} skipped:{(fighter == null ? "not-in-scope" : fighter.PendingWrite ? "pending-write" : "attack-stage")}");
                    continue;
                }
                fighter.JointPick = entry.Value.Target;
                if (TracingEnabled) ManagedChargeTargetPlanner.Tracing = true;
                Pub($"#{entry.Key} excursion=#{entry.Value.Target} until={entry.Value.Until:F2} applied");
            }
            foreach (int id in expired) _excursions.Remove(id);
        }

        internal static bool TracingEnabled => McLog.Mode >= 1;

        private Agent AgentById(int id)
        {
            foreach (ActorSnapshot snapshot in _lastSnapshots.Values)
                if (snapshot.Agent != null && snapshot.Id == id) return snapshot.Agent;
            return null;
        }

        // research/30: has actorId struck targetId since `since`? -- the temp
        // quick switch ends early on a hit ("completed-by-hit").
        private bool StruckSince(int actorId, int targetId, float since)
        {
            Agent self = AgentById(actorId), victim = AgentById(targetId);
            return self != null && victim != null
                && _recentHits.TryGetValue(victim, out var hit)
                && ReferenceEquals(hit.Attacker, self) && hit.Time >= since;
        }

        // Candidate targets the FSM may demand, best first, current target excluded.
        internal List<int> CandidateTargets(Agent agent, int max)
        {
            var result = new List<int>();
            if (agent == null || max <= 0) return result;
            if (!_lastSnapshots.TryGetValue(agent.Index, out ActorSnapshot snapshot)) return result;
            var options = new List<ManagedChargeTargetPlanner.Candidate>(snapshot.Options);
            options.Sort((a, b) => b.Grade.CompareTo(a.Grade));
            foreach (ManagedChargeTargetPlanner.Candidate option in options)
            {
                if (snapshot.Current != null && option.Id == snapshot.Current.Index) continue;
                result.Add(option.Id);
                if (result.Count >= max) break;
            }
            return result;
        }

        // Ask for a bounded switch. Returns false when the agent is out of scope or
        // the target is not a validated candidate for it.
        internal bool RequestSwitch(Agent agent, int targetId, float seconds)
        {
            if (agent == null || seconds <= 0f) return false;
            if (!_lastSnapshots.TryGetValue(agent.Index, out ActorSnapshot snapshot)) return false;
            if (!snapshot.Validated.Contains(targetId)) return false;
            float now = agent.Mission != null ? agent.Mission.CurrentTime : 0f;
            _excursions[agent.Index] = (targetId, now + seconds, now);
            Pub($"#{agent.Index} excursion requested target=#{targetId} for {seconds:F1}s");
            return true;
        }

        // Static entry for the console / FSM: switch agent -> target for N seconds.
        internal static bool RequestSwitchFor(int agentIndex, int targetId, float seconds)
        {
            if (_active == null) return false;
            Mission mission = Mission.Current;
            if (mission == null) return false;
            foreach (Agent agent in mission.Agents)
                if (agent != null && agent.Index == agentIndex) return _active.RequestSwitch(agent, targetId, seconds);
            return false;
        }

        internal static List<int> CandidatesFor(int agentIndex, int max)
        {
            if (_active == null) return new List<int>();
            Mission mission = Mission.Current;
            if (mission == null) return new List<int>();
            foreach (Agent agent in mission.Agents)
                if (agent != null && agent.Index == agentIndex) return _active.CandidateTargets(agent, max);
            return new List<int>();
        }

        private ActorSnapshot BuildSnapshot(Agent actor, Mission mission, bool arena, float now,
            Dictionary<Agent, Agent> targets, Dictionary<Agent, AgentSample> samples,
            Dictionary<int, List<AgentSample>> targetPoolByTeam, Dictionary<Agent, int> pressure, HashSet<Agent> closeMelee,
            HashSet<int> pileTargets, HashSet<int> pressuredAllyHint, List<FightPair> fightPairs,
            Dictionary<int, Vec2> lineCentre, Dictionary<int, Vec2> lineFacing)
        {
            if (actor == null || actor.Team == null || !samples.TryGetValue(actor, out AgentSample actorSample)) return null;
            float reach = ReachOf(actor);
            Vec2 heading = HeadingFor(actor, arena);
            targets.TryGetValue(actor, out Agent current);
            if (!IsTargetValid(actor, current, mission, arena)) current = null;
            Vec2 offset = current != null && samples.TryGetValue(current, out AgentSample incumbentSample)
                ? incumbentSample.Position.AsVec2 - actorSample.Position.AsVec2 : Vec2.Zero;

            // This is targeting intent, not proof of physical engagement. The
            // commitment layer applies proximity hysteresis to combat locks.
            bool currentIncoming = current != null && targets.TryGetValue(current, out Agent currentTarget)
                && ReferenceEquals(currentTarget, actor);

            bool actionInFlight = IsAttackStage(actor)
                || mission.GetMissionBehavior<CombatAiMissionBehavior>()?.HasCommittedAction(actor) == true;
            ActorSnapshot snapshot = new ActorSnapshot
            {
                Agent = actor,
                Id = actor.Index,
                Team = actor.Team.TeamIndex,
                Reach = reach,
                Current = current,
                CurrentIncoming = currentIncoming,
                CurrentInMeleeFront = current != null && InMeleeFront(heading, offset, reach),
                BackLine = lineCentre.TryGetValue(actor.Team.TeamIndex, out Vec2 bc)
                    && lineFacing.TryGetValue(actor.Team.TeamIndex, out Vec2 bf)
                    && Vec2.DotProduct(actorSample.Position.AsVec2 - bc, bf) < -1.5f,
                Held = _pendingWrites.ContainsKey(actor) || actionInFlight,
                PendingWrite = _pendingWrites.ContainsKey(actor),
                InAttack = !_pendingWrites.ContainsKey(actor) && actionInFlight
            };
            if (snapshot.PendingWrite)
            {
                snapshot.HeldReason = "pending-write";
                return snapshot;
            }
            if (snapshot.InAttack) snapshot.HeldReason = "attack-stage";

            List<ManagedChargeTargetPlanner.Candidate> raw = snapshot.Raw;
            Vec2 actorPos = actorSample.Position.AsVec2;
            // A fighter already in a double-up gets a wider look, so a free
            // enemy nearby can always end the pile instead of it persisting.
            bool onPile = current != null && pileTargets.Contains(current.Index);
            float radius = onPile ? MathF.Max(FreeEnemyMeters, MathF.Min(8f, 5f * reach))
                : MathF.Min(8f, 4f * reach);
            bool haveHit = _recentHits.TryGetValue(actor, out var hit) && now - hit.Time <= RecentHitSeconds;
            if (!haveHit) _recentHits.Remove(actor);
            float incomingRange = MathF.Max(IncomingMeters, offset.Length * 1.35f + 2f);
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
                    if (enemy == actor) continue;
                    Vec2 toEnemy = enemySample.Position.AsVec2 - actorPos;
                    float flatDistance = toEnemy.Length;
                    bool incumbent = current != null && enemy.Index == current.Index;
                    bool recentHit = haveHit && ReferenceEquals(enemy, hit.Attacker);
                    targets.TryGetValue(enemy, out Agent enemyTarget);
                    bool incoming = ReferenceEquals(enemyTarget, actor);
                    bool incomingKnown = incoming;
                    // An enemy that is targeting this fighter is known out to
                    // 20 m even when it is outside the normal candidate radius.
                    bool helpingAlly = pressuredAllyHint.Contains(enemy.Index);
                    // A fighter with no target yet must always be able to charge:
                    // distance never hides enemies from it (the grade already
                    // prefers near ones). The radius only narrows the choices of
                    // a fighter that already has a target -- without this, spawn
                    // distances (20-60 m) produce empty candidate lists and the
                    // charge stands still until the enemy walks close (ai135).
                    bool unengaged = current == null;
                    if (!unengaged && !incumbent && !(incomingKnown && flatDistance <= incomingRange)
                        && !(helpingAlly && flatDistance <= HelpMeters)
                        && flatDistance > MathF.Max(radius, ReliefMeters)) continue;
                    if (!IsTargetValid(actor, enemy, mission, arena)) continue;
                    if (GroupLedCharge && !_groupOrders.AllowsTarget(actor.Index, enemy.Index, flatDistance, reach, incumbent, recentHit))
                        continue;

                    Vec2 unitTarget = flatDistance > 0.001f ? toEnemy / flatDistance : Vec2.Zero;
                    float front = heading.LengthSquared > 0.0001f
                        ? Vec2.DotProduct(heading.Normalized(), unitTarget) : 0f;
                    Vec2 relativeVelocity = (enemySample.Velocity - actorSample.Velocity).AsVec2;
                    Vec2 projectedOffset = toEnemy + relativeVelocity * 0.5f;
                    float projected = MathF.Max(0.2f, projectedOffset.Length / reach);
                    float distance = flatDistance / reach;
                    int pressuredAlly = -1;
                    if (!incoming && enemyTarget != null && enemyTarget.Team == actor.Team && closeMelee.Contains(enemy)
                        && pressure.TryGetValue(enemyTarget, out int attackers) && attackers >= 2)
                        pressuredAlly = enemyTarget.Index;
                    Vec2 actorLead = actorSample.Position.AsVec2 + actorSample.Velocity.AsVec2 * LeadSeconds;
                    Vec2 enemyLead = enemySample.Position.AsVec2 + enemySample.Velocity.AsVec2 * LeadSeconds;
                    float leadDistance = (enemyLead - actorLead).Length;
                    int crossing = CountCrossings(actorSample, enemySample, fightPairs);
                    bool flank = false;
                    if (lineFacing.TryGetValue(actor.Team.TeamIndex, out Vec2 teamFacing)
                        && teamFacing.LengthSquared > 0.0001f && flatDistance > 0.001f)
                    {
                        Vec2 unit = toEnemy / flatDistance;
                        float dot = Vec2.DotProduct(teamFacing, unit);
                        flank = dot < 0.5f;   // more than 60 degrees off the team's front
                    }
                    float grade = ManagedChargeTargetPlanner.Grade(distance, projected, front, incumbent)
                        / (1f + 0.5f * Math.Min(crossing, 2));
                    if (grade > 0f && grade < float.PositiveInfinity)
                        raw.Add(new Candidate(enemy.Index, grade, flatDistance, front, incoming, recentHit,
                            projectedDistance: projectedOffset.Length, pressuredAlly: pressuredAlly, crossing: crossing,
                            leadDistance: leadDistance, flank: flank));
                }
            }
            if (raw.Count == 0)
            {
                if (current != null)
                {
                    snapshot.Held = true;
                    snapshot.HeldReason = "no-options";
                }
                return snapshot;
            }

            int currentId = current != null ? current.Index : -1;
            raw.Sort((x, y) =>
            {
                int xPriority = x.Id == currentId ? 4 : Threat(x) > 0 ? Threat(x) + 1 : LocalRelief(x) ? 1 : 0;
                int yPriority = y.Id == currentId ? 4 : Threat(y) > 0 ? Threat(y) + 1 : LocalRelief(y) ? 1 : 0;
                if (xPriority != yPriority) return yPriority.CompareTo(xPriority);
                if (x.Grade != y.Grade) return y.Grade.CompareTo(x.Grade);
                return x.Id.CompareTo(y.Id);
            });
            return snapshot;
        }

        // Living teammates standing between the fighter and this enemy, within
        // about a metre of the straight route. Each one is a crossing.
        // A fighting pair, projected by the movement each fighter is producing.
        private readonly struct FightPair
        {
            public readonly int First, Second;
            public readonly Vec2 A, B;
            public FightPair(int first, int second, Vec2 a, Vec2 b) { First = first; Second = second; A = a; B = b; }
        }

        // Every pair of fighters that hold each other as targets and are close
        // enough to be trading blows. This is the "other pair fighting" a diagonal
        // route passes through; facing alone can never show it.
        private static List<FightPair> CollectFightPairs(Dictionary<Agent, Agent> targets,
            Dictionary<Agent, AgentSample> samples)
        {
            var pairs = new List<FightPair>();
            foreach (KeyValuePair<Agent, Agent> entry in targets)
            {
                Agent p = entry.Key, q = entry.Value;
                if (q == null || p.Team == null || q.Team == null || p.Team == q.Team) continue;
                if (!targets.TryGetValue(q, out Agent back) || !ReferenceEquals(back, p)) continue;
                if (!samples.TryGetValue(p, out AgentSample ps) || !samples.TryGetValue(q, out AgentSample qs)) continue;
                Vec2 a = ps.Position.AsVec2 + ps.Velocity.AsVec2 * LeadSeconds;
                Vec2 b = qs.Position.AsVec2 + qs.Velocity.AsVec2 * LeadSeconds;
                if ((b - a).LengthSquared > PairContactMeters * PairContactMeters) continue;
                if (p.Index > q.Index) continue;   // one entry per pair
                pairs.Add(new FightPair(p.Index, q.Index, a, b));
            }
            return pairs;
        }

        // Count the fighting pairs whose gap the route to this enemy passes through:
        // the pair must sit on opposite sides of the route, with the crossing point
        // between us and the enemy.
        private static int CountCrossings(AgentSample actor, AgentSample enemy, List<FightPair> pairs)
        {
            Vec2 actorPos = actor.Position.AsVec2 + actor.Velocity.AsVec2 * LeadSeconds;
            Vec2 enemyPos = enemy.Position.AsVec2 + enemy.Velocity.AsVec2 * LeadSeconds;
            Vec2 route = enemyPos - actorPos;
            if (route.LengthSquared < 0.0001f) return 0;
            int count = 0;
            foreach (FightPair pair in pairs)
            {
                if (pair.First == actor.Id || pair.Second == actor.Id
                    || pair.First == enemy.Id || pair.Second == enemy.Id) continue;
                // The route must actually cross the segment between the two
                // fighters: that is the shortest way to the target going through
                // their fight. One-sided tests let a route that merely passes
                // near the pair count as a diagonal.
                Vec2 between = pair.B - pair.A;
                float sideA = between.x * (actorPos.y - pair.A.y) - between.y * (actorPos.x - pair.A.x);
                float sideB = between.x * (enemyPos.y - pair.A.y) - between.y * (enemyPos.x - pair.A.x);
                float sideP = route.x * (pair.A.y - actorPos.y) - route.y * (pair.A.x - actorPos.x);
                float sideQ = route.x * (pair.B.y - actorPos.y) - route.y * (pair.B.x - actorPos.x);
                bool throughGap = sideA * sideB < 0f && sideP * sideQ < 0f;

                // Where along the route the pair sits (0 = me, 1 = the enemy).
                float t = MathF.Abs(sideP) / (MathF.Abs(sideP) + MathF.Abs(sideQ));
                if (t < 0.12f || t > 0.95f) continue;          // behind us or past the enemy
                if (throughGap) { count++; continue; }

                // Not exactly between them, but the pair stands in the corridor we
                // have to walk through: they are an obstacle, so this is still a
                // diagonal approach rather than a clean lane.
                Vec2 mid = (pair.A + pair.B) * 0.5f;
                Vec2 midOff = mid - actorPos;
                float along = Vec2.DotProduct(midOff, route) / route.LengthSquared;
                if (along < 0.12f || along > 0.95f) continue;
                float perp = (midOff - route * along).Length;
                if (perp <= PairObstacleMeters) count++;
            }
            return count;
        }

        // Count close, actual melee target claims, not projected picks. A
        // distant enemy chasing the same ally does not make it a local 2v1.
        private static Dictionary<Agent, int> CountLocalAttackers(Dictionary<Agent, Agent> targets,
            Dictionary<Agent, AgentSample> samples, bool arena, out HashSet<Agent> closeMelee)
        {
            var pressure = new Dictionary<Agent, int>();
            closeMelee = new HashSet<Agent>();
            foreach (KeyValuePair<Agent, Agent> pair in targets)
            {
                Agent attacker = pair.Key, victim = pair.Value;
                if (victim == null || !samples.TryGetValue(victim, out AgentSample target) || !victim.IsHuman
                    || !attacker.IsHuman || attacker.HasMount || !attacker.IsEnemyOf(victim)
                    || (arena && (!CombatAiState.ArenaRoster.Contains(attacker.Index)
                        || !CombatAiState.ArenaRoster.Contains(victim.Index)))) continue;
                float radius = attacker.IsMainAgent ? 6f : NearbyMeters;
                if ((samples[attacker].Position.AsVec2 - target.Position.AsVec2).LengthSquared
                    > radius * radius) continue;
                WeaponInfo weapon = attacker.GetWieldedWeaponInfo(Agent.HandIndex.MainHand);
                if (!weapon.IsValid || !weapon.IsMeleeWeapon || weapon.IsRangedWeapon) continue;
                closeMelee.Add(attacker);
                pressure[victim] = pressure.TryGetValue(victim, out int count) ? count + 1 : 1;
            }
            return pressure;
        }

        private int ValidateCandidates(List<ActorSnapshot> actors, Dictionary<int, Agent> byId, float now, bool arena)
        {
            if (actors.Count == 0) return 0;
            _pathRejected = 0;
            _pathErrors = 0;
            int budget = arena ? Math.Min(800, actors.Count * 20) : Math.Min(320, Math.Max(40, actors.Count * 8));
            _pathBudget = budget;
            int start = _pathRotation % actors.Count;
            _pathRotation = (start + Math.Max(1, Math.Min(budget, actors.Count / 2))) % actors.Count;
            int depth = 0;
            foreach (ActorSnapshot actor in actors)
                depth = Math.Max(depth, actor.Raw.Count);
            // One candidate per fighter per round. Even after the budget runs
            // out, consult cached checks and keep "not checked" distinct from blocked.
            for (int rank = 0; rank < depth; rank++)
            {
                for (int i = 0; i < actors.Count; i++)
                {
                    ActorSnapshot actor = actors[(start + i) % actors.Count];
                    if (rank >= actor.Raw.Count) continue;
                    ManagedChargeTargetPlanner.Candidate candidate = actor.Raw[rank];
                    bool nearby = LocalRelief(candidate);
                    bool? valid = ValidatePath(actor.Agent, byId[candidate.Id], now, arena,
                        arena || rank < 8 || nearby, out float pathDistance);
                    if (valid == true)
                    {
                        actor.Options.Add(candidate.WithPathDistance(pathDistance));
                        actor.Validated.Add(candidate.Id);
                    }
                    else if (!valid.HasValue && nearby)
                        actor.PendingNearby = true;
                    else if (valid == false && actor.Current?.Index == candidate.Id)
                    {
                        actor.CurrentBlocked = true;
                        actor.CurrentInMeleeFront = false;
                    }
                }
            }
            return budget - _pathBudget;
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
                int wantCur = snapshot.Current != null ? snapshot.Current.Index : -1;
                bool wants = desiredId >= 0 && desiredId != wantCur;
                if (_pendingWrites.ContainsKey(actor))
                {
                    if (wants) Pub($"#{actor.Index} want=#{desiredId} cur=#{wantCur} skipped:pending-write");
                    continue;
                }
                if (desiredId == -2)
                {
                    // ai142 (bug 1): the commitment layer said HOLD/SUPPORT --
                    // honor it. The old path kept the incumbent, so a pile the
                    // planner decided to break never actually dissolved.
                    if (_owned.ContainsKey(actor)) { ReleaseOwned(actor); _released++; }
                    Pub($"#{actor.Index} hold -> released-ownership");
                    continue;
                }
                if (desiredId < 0)
                {
                    // Releasing ownership here would switch native auto-targeting back
                    // on and let native pick its own chain/backstab target. Keep a
                    // valid incumbent under managed control instead.
                    if (_owned.ContainsKey(actor) && snapshot.Current != null
                        && IsTargetValid(actor, snapshot.Current, mission, arena))
                    {
                        _keptOwned++;
                        Pub($"#{actor.Index} cur=#{wantCur} no-desired-target kept-ownership");
                        continue;
                    }
                    if (_owned.ContainsKey(actor)) { ReleaseOwned(actor); _released++; }
                    Pub($"#{actor.Index} cur=#{wantCur} no-desired-target released-ownership");
                    continue;
                }
                if (!agentById.TryGetValue(desiredId, out Agent desired) || !IsTargetValid(actor, desired, mission, arena))
                {
                    if (_owned.ContainsKey(actor)) ReleaseOwned(actor);
                    Pub($"#{actor.Index} want=#{desiredId} cur=#{wantCur} skipped:invalid-target");
                    continue;
                }

                Agent engineCurrent = null;
                try { engineCurrent = actor.GetTargetAgent(); } catch (Exception) { }
                bool alreadyOwned = _owned.TryGetValue(actor, out Agent ownedTarget);
                // ai142 (bug 2): adoption of a matching native pick is
                // native-write-war machinery. In full bypass the native slot is
                // parallel noise and must never decide the matrix; the normal
                // write path below handles it.
                if (engineCurrent == desired && NativeWritesEnabled)
                {
                    // Adopt a valid native pick without a redundant mailbox write.
                    if (!alreadyOwned)
                    {
                        try { actor.SetAutomaticTargetSelection(false); }
                        catch (Exception ex)
                        {
                            ConfirmLog($"[MCHARGE] adopt-failed agent=#{actor.Index} error={ex.GetType().Name}");
                            continue;
                        }
                        if (_logCount < MaxPublicationLogs)
                        {
                            _logCount++;
                            CombatAiLog.Log($"[MCHARGE] adopt agent=#{actor.Index} target=#{desired.Index} team={snapshot.Team}");
                        }
                    }
                    // ai141: an adopted target MUST get the write-hold too --
                    // clearing _issuedAt left holdAge=- (no hold at all) and the
                    // next pass could immediately switch away (target churn).
                    _owned[actor] = desired;
                    _issuedAt[actor] = mission != null ? mission.CurrentTime : 0f;
                    continue;
                }
                if (!wants && alreadyOwned && ownedTarget == desired)
                {
                    // FULL-BYPASS: the matrix already holds the planned target and
                    // nothing reads the native bank, so there is literally nothing
                    // to write. Without this early-out every fighter republished its
                    // unchanged assignment every pass (the engine slot virtually
                    // never matches the matrix), and each redundant write RESET
                    // _issuedAt -- the write-hold clock never aged -- while the
                    // write pipeline spammed attack-stage drops on the noise
                    // (ai139: all 300 invalid-publication lines were redundant
                    // same-target writes). The hold must measure time since the
                    // last REAL switch, or it is meaningless.
                    _keptOwned++;
                    continue;
                }
                if (!snapshot.Validated.Contains(desiredId))
                {
                    // Never release here: the rotating path cache not re-validating
                    // a target THIS pass is not evidence of unreachability, and
                    // releasing the owned target caused mid-fight target loss and
                    // reassignment churn (ai138: #255 dropped its mutual partner
                    // twice). The write is simply skipped -- ownership persists,
                    // the enforce pass keeps re-asserting it, and the write lands
                    // once validation rotates back. Genuine unreachability is the
                    // planner's business (CurrentBlocked), not the write gate's.
                    Pub($"#{actor.Index} want=#{desiredId} cur=#{wantCur} skipped:not-validated kept-ownership");
                    continue;
                }
                if (alreadyOwned && ownedTarget == desired)
                {
                    // A write still in flight was already handled above (the
                    // pending-write skip), so reaching this point means the last
                    // write RESOLVED and the fresh engine read still shows
                    // something else: the native AI re-applied its own pick over
                    // our commit. Re-queue the write instead of waiting out the
                    // release window -- ai29 showed ten peel commits each
                    // silently reverted within ~0.3s while this path kept
                    // skipping, which held a 2v1 in place for seconds.
                    Pub($"#{actor.Index} want=#{desiredId} cur=#{wantCur} requeue:owned-drift");
                }
                _pubQueued++;
                if (wants) Pub($"#{actor.Index} want=#{desiredId} cur=#{wantCur} queued");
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
            List<Publication> publications, Dictionary<int, int> desiredByActor, Dictionary<int, ActorSnapshot> snapshots,
            Dictionary<int, float> approachSavings)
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
                    // FULL-BYPASS: does the exchange partner still hold its half of
                    // the swap? The matrix is authoritative -- the native slot is
                    // parallel noise and misread here dropped one-sided swap writes
                    // whose counterpart was already correctly in place.
                    Agent counterpartCurrent = null;
                    if (!_owned.TryGetValue(counterpart.Agent, out counterpartCurrent) || counterpartCurrent == null)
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
                    else
                        Pub($"#{publication.Snapshot.Id} want=#{publication.Target.Index} " +
                            $"skipped:invalid-publication(attackStage={(IsAttackStage(publication.Snapshot.Agent) ? 1 : 0)}," +
                            $"inScope={(InScope(publication.Snapshot.Agent, mission, arena, field) ? 1 : 0)}," +
                            $"targetValid={(IsTargetValid(publication.Snapshot.Agent, publication.Target, mission, arena) ? 1 : 0)}," +
                            $"validated={(publication.Snapshot.Validated.Contains(publication.Target.Index) ? 1 : 0)})");
                    continue;
                }
                if (publication.PairKey < 0 || processedPairs.Contains(publication.PairKey)) continue;
                processedPairs.Add(publication.PairKey);
                List<Publication> pair = pairMembers[publication.PairKey];
                bool joint = publication.PairKey >= JointKeyBase;
                // A joint group with one publication is complete: the other members
                // already hold their joint target and need no write.
                if (pair.Count < (joint ? 1 : 2))
                {
                    Pub($"group={publication.PairKey} dropped:members={pair.Count}");
                    continue;
                }
                bool allValid = true;
                foreach (Publication member in pair)
                    if (!ValidatePublication(member, mission, arena, field, joint)) { allValid = false; break; }
                if (allValid) valid.AddRange(pair);
            }

            var writtenPairs = new HashSet<int>();
            for (int i = 0; i < valid.Count; i++)
            {
                Publication publication = valid[i];
                if (publication.PairKey != 0)
                {
                    if (publication.PairKey < 0 || writtenPairs.Contains(publication.PairKey)) continue;
                    writtenPairs.Add(publication.PairKey);
                    List<Publication> members = valid.FindAll(v => v.PairKey == publication.PairKey);
                    bool joint = publication.PairKey >= JointKeyBase;
                    if (members.Count < (joint ? 1 : 2))
                    {
                        Pub($"group={publication.PairKey} dropped-at-write:members={members.Count}");
                        continue;
                    }
                    bool ready = true;
                    foreach (Publication member in members)
                    {
                        if (!NativeWritesEnabled)
                        {
                            // FULL-BYPASS: matrix writes are same-pass atomic and cost
                            // nothing mid-swing -- there is no native staging funnel to
                            // wipe combat state, no commit latency to race, and the
                            // engine slot is never read. The cancel/incumbent gates
                            // below exist only for the native write war; here they made
                            // coordinated moves impossible, because in an active melee
                            // someone is always mid-release (ai139: every clean-2v2
                            // write aborted on attack-release-committed forever).
                            if (!LiveWriteReady(member, mission, arena, field, joint)) { ready = false; break; }
                            continue;
                        }
                        if (joint && IsAttackStage(member.Snapshot.Agent) && !TryCancelUnreleasedAttack(member.Snapshot.Agent))
                        {
                            Pub($"#{member.Snapshot.Id} skipped:attack-release-committed");
                            ready = false;
                            break;
                        }
                        if (!LiveWriteReady(member, mission, arena, field, joint) || !StillOnIncumbent(member.Snapshot))
                        {
                            ready = false;
                            break;
                        }
                    }
                    if (!ready) continue;
                    foreach (Publication member in members) WritePublication(member, now);
                    for (int a = 0; a < members.Count; a++)
                    {
                        _swaps.MarkExchanged(members[a].Snapshot.Id, now);
                        for (int b = a + 1; b < members.Count; b++)
                            _swaps.Record(members[a].Snapshot.Id, members[b].Snapshot.Id, now);
                    }
                    if (_swapLogCount < MaxPublicationLogs)
                    {
                        _swapLogCount++;
                        string reason = members.Count == 2 && approachSavings.TryGetValue(members[0].Snapshot.Id, out float saving)
                            ? $"approach saving={saving:F2}" : members.Count == 2 ? "threat" : $"joint size={members.Count}";
                                                // Snapshot.Current can be null (no engine target yet) and
                        // this log line once killed the whole publishing pass.
                        string moves = string.Join(" ", members.ConvertAll(m =>
                            $"#{m.Snapshot.Id}:#{(m.Snapshot.Current != null ? m.Snapshot.Current.Index.ToString() : "-")}->#{m.Target.Index}"));
                        CombatAiLog.Log($"[MCHARGE] swap-queued reason={reason} {moves}");
                    }
                    continue;
                }
                if (LiveWriteReady(publication, mission, arena, field))
                    WritePublication(publication, now);
                else
                    Pub($"#{publication.Snapshot.Id} want=#{publication.Target.Index} " +
                        $"skipped:not-ready-at-write(attackStage={(IsAttackStage(publication.Snapshot.Agent) ? 1 : 0)}," +
                        $"inScope={(InScope(publication.Snapshot.Agent, mission, arena, field) ? 1 : 0)}," +
                        $"targetValid={(IsTargetValid(publication.Snapshot.Agent, publication.Target, mission, arena) ? 1 : 0)})");
            }

            // FULL-BYPASS: this confirmation loop is native-write-war machinery --
            // it confirms the engine staging funnel actually committed our write,
            // releasing ownership when the commit never landed. In full bypass the
            // matrix write IS the assignment (same-pass atomic, nothing external
            // to confirm), and the engine slot carries native's own parallel noise
            // picks, which virtually never match the matrix. Left active here it
            // released EVERY stable assignment ~1s after its last real write (the
            // redundant-republish skip stopped refreshing _issuedAt), producing a
            // release->replan sawtooth: ownership flicker in MatrixAttackersOn,
            // melee-stickiness bypassed on the re-plan, and constant
            // "assigned target=" rewrite spam. Ownership ends when the planner
            // says so (invalid target / out of scope / death), never because the
            // parallel native system picked something else.
            if (NativeWritesEnabled)
            {
                _releaseBuffer.Clear();
                foreach (KeyValuePair<Agent, Agent> pair in _owned)
                {
                    Agent actor = pair.Key;
                    Agent wanted = pair.Value;
                    if (actor == null || wanted == null || actor.Mission != mission) continue;
                    Agent effective = null;
                    try { effective = actor.GetTargetAgent(); } catch (Exception) { }
                    if (effective == wanted) continue;
                    if (_issuedAt.TryGetValue(actor, out float issued) && now - issued <= ConfirmTimeoutSeconds) continue;
                    ConfirmLog($"[MCHARGE] release-mismatch agent=#{actor.Index} owned=#{wanted.Index} engine=#{(effective != null ? effective.Index : -1)}");
                    _releaseBuffer.Add(actor);
                }
                foreach (Agent actor in _releaseBuffer)
                    ReleaseOwned(actor);
            }
        }

        private bool ValidatePublication(Publication publication, Mission mission, bool arena, bool field,
            bool allowAttackStage = false)
        {
            Agent actor = publication.Snapshot.Agent;
            Agent target = publication.Target;
            return InScope(actor, mission, arena, field) && (allowAttackStage || !IsAttackStage(actor))
                && IsTargetValid(actor, target, mission, arena)
                && publication.Snapshot.Validated.Contains(target.Index);
        }

        // Cancel a swing that has not released yet, so a coordinated switch can
        // happen while the fighter is attacking. A released blow is left alone.
        internal static bool TryCancelUnreleasedAttack(Agent agent)
        {
            try
            {
                Agent.ActionStage stage = agent.GetCurrentActionStage(1);
                if (stage == Agent.ActionStage.AttackRelease) return false;
                if (stage != Agent.ActionStage.AttackReady && stage != Agent.ActionStage.AttackQuickReady) return true;
                return agent.SetActionChannel(1, ActionIndexCache.act_none, true, (AnimFlags)0, 0f, 1f,
                    -0.2f, 0.4f, 0f, false, -0.2f, 0, true);
            }
            catch (Exception) { return false; }
        }

        private struct Publication
        {
            public ActorSnapshot Snapshot;
            public Agent Target;
            public bool AlreadyOwned;
            public int PairKey;
        }

        private bool LiveWriteReady(Publication publication, Mission mission, bool arena, bool field,
            bool allowAttackStage = false)
        {
            Agent actor = publication.Snapshot.Agent;
            Agent target = publication.Target;
            return InScope(actor, mission, arena, field) && (allowAttackStage || !IsAttackStage(actor))
                && IsTargetValid(actor, target, mission, arena);
        }

        private static bool StillOnIncumbent(ActorSnapshot snapshot)
        {
            try { return snapshot.Agent.GetTargetAgent() == snapshot.Current; }
            catch (Exception) { return false; }
        }

        private bool WritePublication(Publication publication, float now)
        {
            Agent actor = publication.Snapshot.Agent;
            try
            {
                Agent pre = null;
                try { pre = actor.GetTargetAgent(); } catch (Exception) { }
                int preId = pre != null ? pre.Index : -1;
                if (!NativeWritesEnabled)
                {
                    // FULL-BYPASS: the matrix is the only target registry. No
                    // native writes, no auto-select tampering, no cache resets,
                    // no behavior forces -- the engine keeps its own slot alive
                    // on its own and behavior never reads it.
                    _owned[actor] = publication.Target;
                    _issuedAt[actor] = now;
                    _pubWritten++;
                    _wroteThisPass.Add(actor.Index);
                    Pub($"#{actor.Index} assigned target=#{publication.Target.Index} " +
                        $"group={(publication.PairKey >= JointKeyBase ? "joint#" + (publication.PairKey - JointKeyBase) : publication.PairKey > 0 ? "pair#" + publication.PairKey : "-")}");
                    if (_logCount < MaxPublicationLogs)
                    {
                        _logCount++;
                        CombatAiLog.Log($"[MCHARGE] agent=#{actor.Index} matrix=#{publication.Target.Index} team={publication.Snapshot.Team} pre=#{preId}");
                    }
                    return true;
                }
                if (!publication.AlreadyOwned)
                {
                    actor.SetAutomaticTargetSelection(false);
                    actor.ResetEnemyCaches();
                }
                actor.SetTargetAgent(publication.Target);
                actor.ForceAiBehaviorSelection();
                _forceCount++;
                Agent imm = null;
                try { imm = actor.GetTargetAgent(); } catch (Exception) { }
                int immId = imm != null ? imm.Index : -1;
                _owned[actor] = publication.Target;
                _issuedAt[actor] = now;
                _pubWritten++;
                _wroteThisPass.Add(actor.Index);
                Pub($"#{actor.Index} written pre=#{preId} imm=#{immId} target=#{publication.Target.Index} " +
                    $"group={(publication.PairKey >= JointKeyBase ? "joint#" + (publication.PairKey - JointKeyBase) : publication.PairKey > 0 ? "pair#" + publication.PairKey : "-")}");
                _pendingWrites[actor] = new PendingWrite { Target = publication.Target, WrittenAt = now, PreId = preId };
                if (_logCount < MaxPublicationLogs)
                {
                    _logCount++;
                    CombatAiLog.Log($"[MCHARGE] agent=#{actor.Index} target=#{publication.Target.Index} team={publication.Snapshot.Team} pre=#{preId} imm=#{immId}");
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
                Pub($"#{(actor != null ? actor.Index : -1)} write-failed {ex.GetType().Name}");
                return false;
            }
        }

        private void SampleGroupContext(Mission mission, bool arena, float now, Dictionary<Agent, Agent> targets,
            Dictionary<Agent, AgentSample> samples, Dictionary<int, List<AgentSample>> pool, List<Agent> scoped)
        {
            var bodies = new List<ManagedGroupTactics.Body>();
            var teams = new Dictionary<int, Team>();
            var playerEnemies = new List<ManagedGroupTactics.Body>();
            var managed = new HashSet<Agent>(scoped);
            Agent player = mission.MainAgent;
            int recentHit = -1;
            float latestHit = -1f;
            foreach (List<AgentSample> group in pool.Values)
                foreach (AgentSample sample in group)
                {
                    Vec2 facing = sample.Agent.LookDirection.AsVec2;
                    var body = new ManagedGroupTactics.Body(sample.Id, sample.Team.TeamIndex, sample.Position.x, sample.Position.y,
                        facing.x, facing.y, inFrontline: managed.Contains(sample.Agent) || sample.Agent == player);
                    teams[sample.Team.TeamIndex] = sample.Team;
                    bodies.Add(body);
                    if (player == null || !IsTargetValid(player, sample.Agent, mission, arena)) continue;
                    playerEnemies.Add(body);
                    if (_recentHits.TryGetValue(sample.Agent, out var hit) && hit.Attacker == player
                        && now - hit.Time <= RecentHitSeconds && hit.Time > latestHit)
                    { recentHit = sample.Id; latestHit = hit.Time; }
                }
            if (player != null && samples.TryGetValue(player, out AgentSample ps)
                && (!arena || CombatAiState.ArenaRoster.Contains(player.Index)))
            {
                int old = _playerFocus.Target;
                Vec2 look = player.LookDirection.AsVec2;
                int focus = _playerFocus.Update(new ManagedGroupTactics.Point(ps.Position.x, ps.Position.y),
                    new ManagedGroupTactics.Point(look.x, look.y), playerEnemies, now, recentHit);
                Agent target = null;
                foreach (List<AgentSample> group in pool.Values)
                {
                    int index = group.FindIndex(s => s.Id == focus);
                    if (index >= 0) { target = group[index].Agent; break; }
                }
                targets[player] = target;
                if (focus != old && McLog.Mode >= 1)
                    McLog.Emit($"[MCCOVER] p={_pass} player=#{player.Index} focus=#{focus} previous=#{old} hit=#{recentHit}");
            }
            else _playerFocus.Clear();

            _sampledIntents.Clear();
            foreach (KeyValuePair<Agent, Agent> pair in targets)
                if (pair.Value != null) _sampledIntents[pair.Key] = pair.Value;
            bool Hostile(int a, int b) => a != b && (teams[a].IsEnemyOf(teams[b]) || teams[b].IsEnemyOf(teams[a]));
            _frontline.Update(bodies, now, Hostile);
            if (GroupLedCharge)
            {
                var brains = mission.GetMissionBehavior<CombatAiMissionBehavior>();
                var units = new List<ManagedGroupCoordination.Unit>(bodies.Count);
                foreach (List<AgentSample> group in pool.Values)
                    foreach (AgentSample sample in group)
                    {
                        bool controlled = managed.Contains(sample.Agent);
                        units.Add(new ManagedGroupCoordination.Unit(sample.Id, sample.Team.TeamIndex,
                            new ManagedGroupTactics.Point(sample.Position.x, sample.Position.y),
                            controlled ? ReachOf(sample.Agent) : 1.55f,
                            targets.TryGetValue(sample.Agent, out Agent intent) && intent != null ? intent.Index : -1, controlled,
                            controlled && ((_recentHits.TryGetValue(sample.Agent, out var struck) && now - struck.Time <= 0.6f)
                                || brains?.IsBaited(sample.Agent) == true)));
                    }
                _groupOrders.Update(units, _frontline, now, Hostile);
            }
            else _groupOrders.Clear();
            _frameMission = mission;
            _frameAt = now;
            if (McLog.Mode >= 1 && _pass % 10 == 0)
            {
                int contact = 0, rejoining = 0;
                var clusters = new HashSet<int>();
                foreach (ManagedGroupTactics.Frame frame in _frontline.Frames.Values)
                {
                    clusters.Add(frame.Group);
                    if (frame.Contact) contact++;
                    if (frame.Rejoining) rejoining++;
                }
                McLog.Emit($"[MCFRONT] p={_pass} t={now:F2} groups={clusters.Count} members={_frontline.Frames.Count} contact={contact} rejoin={rejoining}");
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

        private bool? ValidatePath(Agent actor, Agent target, float now, bool arena, bool allowQuery, out float distance)
        {
            distance = 0f;
            Vec3 actorPosition = actor.Position;
            Vec3 targetPosition = target.Position;
            float flatDistance = (targetPosition.AsVec2 - actorPosition.AsVec2).Length;
            long key = ((long)(uint)actor.Index << 32) | (uint)target.Index;
            if (_pathCache.TryGetValue(key, out PathEntry entry) && entry.Actor == actor && entry.Target == target)
            {
                bool acceptable = PathAcceptable(entry.Distance, flatDistance);
                float ttl = acceptable && arena ? 2f : 0.8f;
                float movement = acceptable && arena ? 0.65f : 0.5f;
                if (now - entry.Time <= ttl
                    && (entry.ActorPosition - actorPosition).Length <= movement
                    && (entry.TargetPosition - targetPosition).Length <= movement)
                {
                    distance = entry.Distance;
                    return acceptable;
                }
            }

            if (!allowQuery || _pathBudget <= 0) return null;
            _pathBudget--;
            float path;
            Vec3 point = targetPosition;
            try { path = actor.GetPathDistanceToPoint(ref point); }
            catch (Exception) { _pathErrors++; return false; }
            distance = path;
            if (!float.IsNaN(path) && !float.IsInfinity(path))
            {
                if (_pathCache.Count > 8192) _pathCache.Clear();
                _pathCache[key] = new PathEntry
                {
                    Time = now,
                    Distance = path,
                    ActorPosition = actorPosition,
                    TargetPosition = targetPosition,
                    Actor = actor,
                    Target = target
                };
            }
            bool ok = PathAcceptable(path, flatDistance);
            if (!ok) _pathRejected++;
            return ok;
        }

        private static bool PathAcceptable(float path, float flatDistance)
            => !(path < 0f || float.IsNaN(path) || float.IsInfinity(path) || path >= 1e5f
                // Ratio for open ground, plus an absolute floor so a target that is
                // already close is never rejected for a few metres of detour.
                || path > MathF.Max(2.5f * MathF.Max(0.75f, flatDistance), flatDistance + 2.5f));

        // Public per-agent scope for the FSM drive: the same filter the managed
        // targeting applies (Charge order, melee, foot, not the player). The
        // arena roster proved fragile - a refresh that lags or replaces the
        // participant list silently killed the whole FSM layer while the
        // fighters fought natively - so the drive gates on this instead.
        internal static bool AgentInManagedScope(Agent agent, Mission mission)
        {
            if (agent == null || mission == null) return false;
            bool arena = ArenaActive(mission);
            bool field = !arena && FieldActive(mission);
            return arena || field ? InScope(agent, mission, arena, field) : false;
        }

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
            if (CombatAiState.FixedTargetManaged) return true;
            Formation formation = agent.Formation;
            // A Charge order detaches agents from their slots, so detachment must

            // NOT exclude them: the order and its Charge state are what matter.

            if (formation == null) return false;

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

        private static bool InMeleeFront(Vec2 facing, Vec2 offset, float reach)
        {
            float d2 = offset.LengthSquared;
            if (!(d2 <= reach * reach)) return false;
            if (d2 < 0.0001f) return true;
            if (facing.LengthSquared < 0.0001f) return false;
            return Vec2.DotProduct(facing.Normalized(), offset / MathF.Sqrt(d2)) >= 0.50f;
        }

        private static Vec2 HeadingFor(Agent agent, bool arena)
        {
            // Body direction, not the travel direction of a strafing fighter
            // or the frozen pre-fight lineup, defines front and rear.
            Vec2 heading = Vec2.Zero;
            try { heading = agent.Frame.rotation.f.AsVec2; }
            catch (Exception) { heading = Vec2.Zero; }
            if (heading.LengthSquared < 0.0001f)
            {
                try { heading = agent.GetMovementDirection(); }
                catch (Exception) { heading = Vec2.Zero; }
            }
            if (heading.LengthSquared < 0.0001f)
            {
                try
                {
                    if (arena) heading = GroupLineup.FacingDir(agent.Index);
                    else if (agent.Formation != null) heading = agent.Formation.Direction;
                }
                catch (Exception) { heading = Vec2.Zero; }
            }
            return heading;
        }

        private void ReleaseOwned(Agent agent)
        {
            RestoreAutoIfLive(agent);
            _owned.Remove(agent);
            _issuedAt.Remove(agent);
            _pendingWrites.Remove(agent);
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
