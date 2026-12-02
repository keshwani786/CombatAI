using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using EasyHook;
using TaleWorlds.Core;
using TaleWorlds.MountAndBlade;

namespace CombatAI
{
    internal static unsafe partial class NativeTargetTrace
    {
        private const int JoinModeRva = 0x697940;
        private const int JoinEvalCallerRva = 0x69646e;
        private const int JoinLogBudget = 24;
        private static readonly object _joinGate = new object();
        private static readonly Dictionary<ulong, JoinDecision> _joinReservations = new Dictionary<ulong, JoinDecision>(64);
        private static volatile JoinSnapshot _joinSnapshot;
        private static int _joinGeneration;
        private static float _joinNextSnapshotTime;
        private static Mission _joinSnapshotMission;
        private static bool _joinPointerAttempted;
        private static bool _joinPointerFailureLogged;
        private static MethodInfo _missionPointerGetter;
        private static bool _joinArmAttempted;
        private static volatile bool _joinReady;
        private static LocalHook _joinHook;
        private static JoinModeFn _joinEntry, _joinOriginal;
        private static int _joinLogCount;
        [ThreadStatic] private static JoinScope _joinScope;

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void JoinModeFn(UIntPtr ai);

        private sealed class JoinSnapshot
        {
            public int Generation;
            public UIntPtr MissionPtr;
            public Mission Mission;
            public int[] ActorTeams;
            public bool[] SwapReady;
            public Dictionary<int, int[]> TeamMembers;
        }

        private sealed class JoinDecision
        {
            public int Generation;
            public int Actor;
            public int Target;
        }

        private sealed class JoinScope
        {
            public UIntPtr Ai;
            public int Actor;
            public bool Valid;
            public JoinSnapshot Snapshot;
            public JoinDecision Decision;
            public JoinSwapTicket? SwapAllowed;
        }

        private struct JoinCandidate
        {
            public int Index;
            public int Slot;
            public int State;
            public float Raw;
            public float Adjusted;
            public float Cost;
            public float D2;
            public byte* Rec;
            public byte* Agent;
        }

        private static bool JoinConfigEnabled => CombatAiState.TargetHookTest && CombatAiState.GfTargetHook
            && NativeTargetScoring.SpreadJoinTest && CombatAiState.OverrideEnabled;

        internal static void ResetJoin()
        {
            lock (_joinGate)
            {
                _joinReservations.Clear();
                _joinSwapTickets.Clear();
                _joinSnapshot = null;
                _joinSnapshotMission = null;
                _joinNextSnapshotTime = 0f;
                Interlocked.Increment(ref _joinGeneration);
            }
        }

        private static ulong JoinKey(int generation, int actor) => ((ulong)(uint)generation << 32) | (uint)actor;

        private static bool TryMissionPointer(Mission mission, out UIntPtr pointer)
        {
            pointer = UIntPtr.Zero;
            if (mission == null) return false;
            try
            {
                if (!_joinPointerAttempted)
                {
                    _joinPointerAttempted = true;
                    PropertyInfo prop = typeof(Mission).GetProperty("Pointer", BindingFlags.Instance | BindingFlags.NonPublic);
                    _missionPointerGetter = prop?.GetGetMethod(true);
                }
                if (_missionPointerGetter == null) return false;
                object value = _missionPointerGetter.Invoke(mission, null);
                if (!(value is UIntPtr)) return false;
                pointer = (UIntPtr)value;
                return pointer != UIntPtr.Zero;
            }
            catch (Exception) { return false; }
        }

        internal static void UpdateJoin(Mission mission)
        {
            if (mission == null) return;
            if (!JoinConfigEnabled || !EnsureJoinArmed())
            {
                _joinSnapshot = null;
                return;
            }
            if (NativeTargetScoring.SpreadJoinCacheTest) EnsureJoinCacheArmed();
            JoinSnapshot old = _joinSnapshot;
            float now = mission.CurrentTime;
            Mission snapshotMission = old != null ? old.Mission : _joinSnapshotMission;
            if (snapshotMission == mission && now < _joinNextSnapshotTime) return;
            _joinSnapshotMission = mission;
            if (!TryMissionPointer(mission, out UIntPtr missionPtr))
            {
                _joinSnapshot = null;
                _joinNextSnapshotTime = now + 0.10f;
                if (!_joinPointerFailureLogged)
                {
                    _joinPointerFailureLogged = true;
                    CombatAiLog.Log("[THJOIN] unavailable: native mission pointer inaccessible");
                }
                return;
            }
            bool newMission = old == null || old.Mission != mission || old.MissionPtr != missionPtr;

            int generation = old != null && !newMission ? old.Generation : Interlocked.Increment(ref _joinGeneration);
            try
            {
                JoinSnapshot built = BuildJoinSnapshot(mission, missionPtr, generation);
                _joinNextSnapshotTime = now + 0.10f;
                _joinSnapshot = built;
            }
            catch (Exception)
            {
                _joinSnapshot = null;
                _joinNextSnapshotTime = now + 0.10f;
            }
        }

        private static JoinSnapshot BuildJoinSnapshot(Mission mission, UIntPtr missionPtr, int generation)
        {
            bool arenaScope = CombatAiState.GroupFightMode && CombatAiState.GroupFree && CombatAiState.GroupNativeTarget
                && GroupLineup.Phase == GroupLineup.Ph.Fight;
            bool controlledElsewhere = CombatAiState.DuelMode || CombatAiState.SparMode || CombatAiState.GroupFightMode || CombatAiState.DuoAttackMode;
            bool fieldScope = mission.Mode == MissionMode.Battle && mission.IsFieldBattle && !mission.IsNavalBattle && !controlledElsewhere;
            Dictionary<int, List<int>> teams = new Dictionary<int, List<int>>(8);
            List<int> actors = new List<int>(64);
            List<int> actorTeams = new List<int>(64);
            List<int> swapReady = NativeTargetScoring.SpreadJoinSwapTest ? new List<int>(64) : null;
            int maxIndex = -1;

            foreach (Agent agent in mission.Agents)
            {
                if (agent == null) continue;
                int index = agent.Index;
                if (index < 0) continue;
                if (index > maxIndex) maxIndex = index;
                int team = -1;
                try { team = agent.Team?.TeamIndex ?? -1; } catch (Exception) { }
                bool living = false;
                try { living = agent.IsActive() && agent.Health > 0f; } catch (Exception) { }
                if (!living || team < 0) continue;
                if (!teams.TryGetValue(team, out List<int> members))
                    teams[team] = members = new List<int>(64);
                members.Add(index);

                bool baseEligible = false;
                try
                {
                    baseEligible = agent.IsHuman && agent.IsAIControlled && !agent.HasMount
                        && !agent.IsRetreating() && !agent.IsUsingGameObject;
                }
                catch (Exception) { }
                if (!baseEligible || (!arenaScope && !fieldScope)) continue;

                bool scoped = false;
                try
                {
                    WeaponInfo weapon = agent.GetWieldedWeaponInfo(Agent.HandIndex.MainHand);
                    bool weaponEligible = weapon.IsValid && weapon.IsMeleeWeapon && !weapon.IsRangedWeapon;
                    if (weaponEligible && arenaScope)
                    {
                        scoped = !CombatAiState.ArenaFightActive || CombatAiState.ArenaRoster.Contains(index);
                    }
                    if (!scoped && weaponEligible && fieldScope)
                    {
                        Formation formation = agent.Formation;
                        if (formation != null && !agent.IsDetachedFromFormation
                            && (agent.GetScriptedFlags() & Agent.AIScriptedFrameFlags.GoToPosition) == 0)
                        {
                            MovementOrder order = formation.GetReadonlyMovementOrderReference();
                            scoped = (order.OrderEnum == MovementOrder.MovementOrderEnum.Charge
                                    || order.OrderEnum == MovementOrder.MovementOrderEnum.ChargeToTarget)
                                && order.MovementState == MovementOrder.MovementStateEnum.Charge;
                        }
                    }
                }
                catch (Exception) { scoped = false; }
                if (scoped)
                {
                    actors.Add(index);
                    actorTeams.Add(team);
                    if (swapReady != null && JoinSwapActionReady(agent)) swapReady.Add(index);
                }
            }

            int[] actorByIndex = new int[maxIndex + 1];
            for (int i = 0; i < actorByIndex.Length; i++) actorByIndex[i] = -1;
            for (int i = 0; i < actors.Count; i++) actorByIndex[actors[i]] = actorTeams[i];
            bool[] swapReadyByIndex = swapReady == null ? null : new bool[maxIndex + 1];
            if (swapReady != null) foreach (int index in swapReady) swapReadyByIndex[index] = true;
            Dictionary<int, int[]> memberArrays = new Dictionary<int, int[]>(teams.Count);
            foreach (KeyValuePair<int, List<int>> pair in teams)
                memberArrays[pair.Key] = pair.Value.ToArray();
            return new JoinSnapshot
            {
                Generation = generation,
                MissionPtr = missionPtr,
                Mission = mission,
                ActorTeams = actorByIndex,
                SwapReady = swapReadyByIndex,
                TeamMembers = memberArrays
            };
        }

        private static bool JoinSwapActionReady(Agent agent)
        {
            try
            {
                Agent.ActionStage stage = agent.GetCurrentActionStage(1);
                return stage == Agent.ActionStage.None || stage == Agent.ActionStage.Defend || stage == Agent.ActionStage.DefendParry;
            }
            catch (Exception) { return false; }
        }

        private static bool EnsureJoinArmed()
        {
            if (_joinArmAttempted) return _joinReady;
            _joinArmAttempted = true;
            try
            {
                bool dependencies = NativeTargetScoring.EnsureArmed()
                    && NativeTargetScoring.EnsureSpreadReady()
                    && EnsureSpreadEvaluatorArmed()
                    && EnsureSpreadPathArmed();
                if (dependencies
                    && Match(0x697940, 0x48,0x8b,0xc4,0x48,0x89,0x58,0x10,0x48,0x89,0x70,0x18,0x55,0x57,0x41,0x57,0x48,0x8d,0x68,0xa1,0x48,0x81,0xec,0xb0,0x00)
                    && Match(0x6a7b15, 0xe8,0x26,0xfe,0xfe,0xff)
                    && Match(0x696469, 0xe8,0xa2,0xce,0xff,0xff,0x48,0x8b,0x10,0x49,0x89,0x55)
                    && Match(0x69811c, 0xe8,0xef,0x07,0x01,0x00,0x48,0x8d,0x8f,0x80,0x01,0x00,0x00,0x41,0x8b,0x16,0xe8,0x10,0x87,0x01,0x00))
                {
                    IntPtr image = NativeTargetGuard.NativeBase;
                    _joinEntry = JoinMode;
                    _joinHook = LocalHook.Create(image + JoinModeRva, _joinEntry, null);
                    _joinOriginal = (JoinModeFn)Marshal.GetDelegateForFunctionPointer(_joinHook.HookBypassAddress, typeof(JoinModeFn));
                    _joinHook.ThreadACL.SetExclusiveACL(Array.Empty<int>());
                    _joinReady = true;
                }
            }
            catch (Exception) { }
            CombatAiLog.Log(_joinReady ? "[THJOIN] ready active native pick override"
                : "[THJOIN] unavailable native targeting unchanged");
            return _joinReady;
        }

        private static int JoinEffectiveTarget(byte* ai) => *(int*)(ai + (ai[0x2258] != 0 ? 0x225c : 0x1504));

        private static bool JoinHandoff(byte* ai)
            => ai[0x2258] != 0 && *(int*)(ai + 0x225c) != *(int*)(ai + 0x1504);

        private static bool JoinActorValid(byte* ai, int idx, JoinSnapshot snapshot)
        {
            if (!JoinConfigEnabled || snapshot == null || ai == null || idx < 0 || idx >= snapshot.ActorTeams.Length) return false;
            byte* mission = *(byte**)(ai + 0x14d8);
            byte* self = *(byte**)ai;
            if (mission == null || self == null || mission != (byte*)snapshot.MissionPtr.ToPointer()) return false;
            int team = snapshot.ActorTeams[idx];
            return team >= 0
                && *(int*)(self + 0x10) == idx
                && *(int*)(self + 0x560) == 1
                && *(int*)(self + 0x558) < 0
                && *(int*)(self + 0x55c) < 0
                && *(byte**)(self + 0x888) == ai
                && *(int*)(self + 0xb60) == team
                && (*(uint*)(ai + 0x2114) & 0x800) == 0;
        }

        private static int CountJoinClaimsLocked(byte* mission, JoinSnapshot snapshot, int team, int victim,
            int exclude, int generation, bool ignoreReservedAway, out int other, out bool unstable)
        {
            other = -1;
            unstable = false;
            if (mission == null || snapshot == null || victim < 0 || team < 0
                || !snapshot.TeamMembers.TryGetValue(team, out int[] members)) return 0;
            int agentCount = *(int*)(mission + 0x62da44);
            int count = 0;
            foreach (int member in members)
            {
                if (member == exclude) continue;
                byte* record = NativeTargetScoring.ActiveRecord(mission, agentCount, member);
                if (record == null || *(int*)(record + 0xb60) != team) continue;
                byte* ai = *(byte**)(record + 0x888);
                if (ai == null) continue;
                int effective = JoinEffectiveTarget(ai);
                bool reservedVictim = false, reservedAway = false;
                if (_joinReservations.TryGetValue(JoinKey(generation, member), out JoinDecision reservation))
                {
                    reservedVictim = reservation.Target == victim;
                    reservedAway = reservation.Target >= 0 && reservation.Target != victim;
                }
                bool claims = reservedVictim || (!(ignoreReservedAway && reservedAway) && effective == victim);
                if (!claims) continue;
                count++;
                if (other < 0 || member < other) other = member;
                if (JoinHandoff(ai)) unstable = true;
            }
            return count;
        }

        private static int CountJoinClaims(byte* mission, JoinSnapshot snapshot, int team, int victim,
            int exclude, int generation)
        {
            lock (_joinGate)
                return CountJoinClaimsLocked(mission, snapshot, team, victim, exclude, generation, false, out _, out _);
        }

        private static bool TryJoinDistance(byte* self, byte* candidate, out float d2)
        {
            d2 = float.PositiveInfinity;
            float reach = *(float*)(self + 0x9b0);
            if (!(reach > 0f && reach <= 10f)) return false;
            byte* selfMotion = *(byte**)(self + 0x20), candidateMotion = *(byte**)(candidate + 0x20);
            if (selfMotion == null || candidateMotion == null) return false;
            float dx = *(float*)(candidateMotion + 0xc) - *(float*)(selfMotion + 0xc);
            float dy = *(float*)(candidateMotion + 0x10) - *(float*)(selfMotion + 0x10);
            d2 = dx * dx + dy * dy;
            return d2 <= 4f * reach * reach;
        }

        private static bool BetterJoinCandidate(float d2, int index, float bestD2, int bestIndex)
            => d2 < bestD2 || (d2 == bestD2 && index < bestIndex);

        private static bool ShouldRedirect(int proposal, int current, int owner, int otherCount, int other)
            => otherCount == 1 && (proposal != current || other < owner);

        private static void ReleaseJoinDecision(JoinScope scope)
        {
            JoinDecision decision = scope?.Decision;
            if (decision == null) return;
            lock (_joinGate)
            {
                ulong key = JoinKey(decision.Generation, decision.Actor);
                if (_joinReservations.TryGetValue(key, out JoinDecision existing) && existing == decision)
                    _joinReservations.Remove(key);
            }
            scope.Decision = null;
        }

        private static void JoinMode(UIntPtr ai)
        {
            if (!JoinConfigEnabled || !_joinReady)
            {
                _joinOriginal(ai);
                return;
            }
            byte* p = (byte*)ai.ToPointer();
            int idx = AgentIndex(p);
            JoinSnapshot snapshot = _joinSnapshot;
            if (!JoinActorValid(p, idx, snapshot))
            {
                JoinScope inactivePrior = _joinScope;
                _joinScope = null;
                try { _joinOriginal(ai); }
                finally { _joinScope = inactivePrior; }
                return;
            }
            JoinScope prior = _joinScope;
            JoinScope scope = new JoinScope
            {
                Ai = ai,
                Actor = idx,
                Snapshot = snapshot,
                Valid = true
            };
            _joinScope = scope;
            try
            {
                _joinOriginal(ai);
                if (scope.SwapAllowed.HasValue)
                {
                    try
                    {
                        JoinSwapTicket ticket = scope.SwapAllowed.Value;
                        if (Interlocked.Increment(ref _joinSwapLogCount) <= JoinLogBudget)
                            CombatAiLog.Log($"[THSWAP] agent=#{idx} peer=#{ticket.Peer} old=#{ticket.From} native=#{ticket.To} result={(JoinEffectiveTarget(p) == ticket.To ? "effective" : "not-taken")}");
                    }
                    catch (Exception) { }
                }
            }
            finally
            {
                ReleaseJoinDecision(scope);
                _joinScope = prior;
            }
        }

        private static IntPtr EvalJoin(UIntPtr ai, byte* p, int idx, IntPtr pair, float range, IntPtr distance, IntPtr aux)
        {
            bool callerOk = false;
            try
            {
                IntPtr ret = HookRuntimeInfo.ReturnAddress;
                callerOk = ret != IntPtr.Zero && ret.ToInt64() - _baseAddress == JoinEvalCallerRva;
            }
            catch (Exception) { callerOk = false; }

            IntPtr result = _evalOriginal(ai, pair, range, distance, aux);
            try
            {
                if (!callerOk || !JoinConfigEnabled || !_joinReady || result == IntPtr.Zero || result != pair
                    || distance == IntPtr.Zero || aux == IntPtr.Zero) return result;
                JoinScope scope = _joinScope;
                if (scope == null || scope.Ai != ai || !scope.Valid || scope.Snapshot == null) return result;
                JoinSnapshot snapshot = scope.Snapshot;
                if (!JoinActorValid(p, idx, snapshot)) return result;
                int* pick = (int*)result.ToPointer();
                int nativePick = pick[0], nativeSlot = pick[1];
                int count = *(int*)(p + 0x1be4);
                if (nativePick < 0 || nativeSlot < 0 || nativeSlot >= count || count > 16
                    || *(int*)(p + 0x1824 + nativeSlot * 0x3c) != nativePick
                    || CacheCandidateReason(p, nativePick) != null) return result;

                byte* self = *(byte**)p;
                byte* mission = *(byte**)(p + 0x14d8);
                if (self == null || mission == null) return result;
                int team = *(int*)(self + 0xb60);
                int current = JoinEffectiveTarget(p);
                bool actorHandoff = JoinHandoff(p);
                JoinDecision decision;
                int otherCount, other;
                bool claimantUnstable;
                lock (_joinGate)
                {
                    JoinSnapshot lockedSnapshot = _joinSnapshot;
                    if (lockedSnapshot == null || lockedSnapshot.Generation != snapshot.Generation
                        || !JoinActorValid(p, idx, lockedSnapshot)) return result;
                    snapshot = lockedSnapshot;
                    scope.Snapshot = lockedSnapshot;
                    decision = new JoinDecision { Generation = lockedSnapshot.Generation, Actor = idx, Target = nativePick };
                    _joinReservations[JoinKey(lockedSnapshot.Generation, idx)] = decision;
                    scope.Decision = decision;
                    otherCount = CountJoinClaimsLocked(mission, lockedSnapshot, team, nativePick, idx,
                        lockedSnapshot.Generation, nativePick == current, out other, out claimantUnstable);
                    if (NativeTargetScoring.SpreadJoinSwapTest && !actorHandoff && !claimantUnstable
                        && otherCount == 1 && nativePick != current
                        && TryAllowJoinSwapLocked(p, self, mission, lockedSnapshot, team, idx, other,
                            current, nativePick, nativeSlot, out JoinSwapTicket allowed))
                    {
                        scope.SwapAllowed = allowed;
                        return result;
                    }
                }
                if (actorHandoff || claimantUnstable || !ShouldRedirect(nativePick, current, idx, otherCount, other))
                    return result;

                JoinCandidate stateOne = new JoinCandidate { Index = -1, Slot = -1, D2 = float.PositiveInfinity };
                JoinCandidate uncheckedOne = new JoinCandidate { Index = -1, Slot = -1, D2 = float.PositiveInfinity };
                bool hasStateOne = false, hasUnchecked = false;
                for (int slot = 0; slot < count; slot++)
                {
                    byte* rec = p + 0x1824 + 0x3c * slot;
                    int candidateIdx = *(int*)rec;
                    // The actor may keep an incumbent that no other teammate is covering.
                    if (candidateIdx == nativePick || candidateIdx == idx) continue;
                    byte* candidate = NativeTargetScoring.ActiveRecord(mission, *(int*)(mission + 0x62da44), candidateIdx);
                    if (candidate == null || !TryJoinDistance(self, candidate, out float d2)) continue;
                    float raw = *(float*)(rec + 4), adjusted = *(float*)(rec + 8);
                    if (!(raw > 0f && raw < float.PositiveInfinity && adjusted > 0f && adjusted < float.PositiveInfinity)) continue;
                    if (CacheCandidateReason(p, candidateIdx) != null) continue;
                    if (CountJoinClaims(mission, snapshot, team, candidateIdx, idx, snapshot.Generation) != 0) continue;
                    float cost = *(float*)(rec + 0x34);
                    int state = *(int*)(rec + 0x38);
                    if (state == 1 && cost >= 0f && cost < 1e30f)
                    {
                        if (!hasStateOne || BetterJoinCandidate(d2, candidateIdx, stateOne.D2, stateOne.Index))
                        {
                            stateOne = new JoinCandidate
                            {
                                Index = candidateIdx, Slot = slot, State = state, Raw = raw, Adjusted = adjusted,
                                Cost = cost, D2 = d2, Rec = rec, Agent = candidate
                            };
                            hasStateOne = true;
                        }
                    }
                    else if (state == 0)
                    {
                        if (!hasUnchecked || BetterJoinCandidate(d2, candidateIdx, uncheckedOne.D2, uncheckedOne.Index))
                        {
                            uncheckedOne = new JoinCandidate
                            {
                                Index = candidateIdx, Slot = slot, State = state, Raw = raw, Adjusted = adjusted,
                                Cost = cost, D2 = d2, Rec = rec, Agent = candidate
                            };
                            hasUnchecked = true;
                        }
                    }
                }

                byte* prepared = stackalloc byte[SpreadPathSize];
                bool preparedValid = false;
                float preparedCost = float.NaN;
                byte* preparedFromMotion = null, preparedToMotion = null;
                IntPtr preparedFromFace = IntPtr.Zero, preparedToFace = IntPtr.Zero;
                if (hasUnchecked && (!hasStateOne || uncheckedOne.D2 <= stateOne.D2))
                {
                    preparedFromMotion = *(byte**)(self + 0x20);
                    preparedToMotion = *(byte**)(uncheckedOne.Agent + 0x20);
                    preparedFromFace = *(IntPtr*)(self + 0xbb8);
                    preparedToFace = *(IntPtr*)(uncheckedOne.Agent + 0xbb8);
                    preparedValid = TryPrepareSpreadPath(p, self, uncheckedOne.Agent, uncheckedOne.Rec,
                        idx, current, uncheckedOne.Index, out preparedCost, out _, join: true, prepared: prepared);
                    if (preparedValid) uncheckedOne.Cost = preparedCost;
                }

                JoinCandidate chosen = new JoinCandidate { Index = -1, Slot = -1 };
                bool hasChosen = false, usePrepared = false;
                if (hasStateOne)
                {
                    chosen = stateOne;
                    hasChosen = true;
                }
                if (preparedValid && (!hasChosen || BetterJoinCandidate(uncheckedOne.D2, uncheckedOne.Index, chosen.D2, chosen.Index)))
                {
                    chosen = uncheckedOne;
                    hasChosen = true;
                    usePrepared = true;
                }
                if (!hasChosen) return result;

                byte* fromMotion = usePrepared ? preparedFromMotion : *(byte**)(self + 0x20);
                byte* toMotion = usePrepared ? preparedToMotion : *(byte**)(chosen.Agent + 0x20);
                bool substituted = false;
                string reason = nativePick != current ? "join" : "peel";
                lock (_joinGate)
                {
                    do
                    {
                        JoinSnapshot currentSnapshot = _joinSnapshot;
                        if (!JoinConfigEnabled || !_joinReady || currentSnapshot == null
                            || currentSnapshot.Generation != decision.Generation
                            || !_joinReservations.TryGetValue(JoinKey(decision.Generation, idx), out JoinDecision held)
                            || held != decision
                            || !JoinActorValid(p, idx, currentSnapshot)
                            || JoinEffectiveTarget(p) != current || JoinHandoff(p)) break;
                        int victimCount = CountJoinClaimsLocked(mission, currentSnapshot, team, nativePick, idx,
                            decision.Generation, nativePick == current, out int victimOther, out bool victimUnstable);
                        if (victimUnstable || !ShouldRedirect(nativePick, current, idx, victimCount, victimOther)) break;
                        if (CountJoinClaimsLocked(mission, currentSnapshot, team, chosen.Index, idx,
                            decision.Generation, false, out _, out _) != 0) break;
                        int liveCount = *(int*)(p + 0x1be4);
                        if (liveCount > 16 || chosen.Slot >= liveCount || nativeSlot >= liveCount
                            || *(int*)(p + 0x1824 + nativeSlot * 0x3c) != nativePick) break;
                        if (*(byte**)(p + 0x14d8) != mission || *(int*)chosen.Rec != chosen.Index
                            || NativeTargetScoring.ActiveRecord(mission, *(int*)(mission + 0x62da44), chosen.Index) != chosen.Agent
                            || *(float*)(chosen.Rec + 4) != chosen.Raw || *(float*)(chosen.Rec + 8) != chosen.Adjusted
                            || *(int*)(chosen.Agent + 0x560) != 1 || *(int*)(chosen.Agent + 0xb60) == team
                            || *(int*)(chosen.Agent + 0x558) >= 0 || (*(uint*)(chosen.Agent + 0x564) & 0x8000000) != 0
                            || *(byte**)(self + 0x20) != fromMotion || *(byte**)(chosen.Agent + 0x20) != toMotion
                            || !TryJoinDistance(self, chosen.Agent, out _)) break;
                        byte* livePath = chosen.Rec + SpreadPathOffset;
                        if (usePrepared)
                        {
                            if (*(int*)(livePath + SpreadPathState) != 0
                                || *(IntPtr*)(self + 0xbb8) != preparedFromFace
                                || *(IntPtr*)(chosen.Agent + 0xbb8) != preparedToFace
                                || !SameSpreadPathPoint(prepared + 4, fromMotion)
                                || !SameSpreadPathPoint(prepared + 0x14, toMotion)) break;
                        }
                        else
                        {
                            if (*(int*)(livePath + SpreadPathState) != 1
                                || *(float*)(livePath + SpreadPathCost) != chosen.Cost) break;
                        }

                        if (usePrepared)
                        {
                            Buffer.MemoryCopy(prepared, livePath, SpreadPathCost + sizeof(float), SpreadPathCost + sizeof(float));
                            *(int*)(livePath + SpreadPathState) = *(int*)(prepared + SpreadPathState);
                        }
                        decision.Target = chosen.Index;
                        pick[0] = chosen.Index;
                        pick[1] = chosen.Slot;
                        *(float*)distance.ToPointer() = chosen.Cost;
                        *(float*)aux.ToPointer() = chosen.Raw;
                        substituted = true;
                    } while (false);
                }
                if (substituted && Interlocked.Increment(ref _joinLogCount) <= JoinLogBudget)
                    CombatAiLog.Log($"[THJOIN] agent=#{idx} victim=#{nativePick} new=#{chosen.Index} reason={reason} slot={chosen.Slot} cost={chosen.Cost:G6}");
            }
            catch (Exception) { }
            return result;
        }
    }
}
