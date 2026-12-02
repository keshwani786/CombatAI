using System;
using System.Runtime.InteropServices;
using System.Threading;
using EasyHook;

namespace CombatAI
{
    internal static unsafe partial class NativeTargetTrace
    {
        private const int JoinFillRva = 0x68e680, JoinFillCaller = 0x696350, JoinFillScoreCaller = 0x68e8e1, JoinFillLimit = 512;
        private static bool _joinCacheArmAttempted;
        private static volatile bool _joinCacheReady;
        private static LocalHook _joinFillHook;
        private static JoinFillFn _joinFillEntry, _joinFillOriginal;
        private static int _joinCacheLogCount;
        [ThreadStatic] private static JoinFillScope _joinFillScope;

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void JoinFillFn(UIntPtr ai, byte full);

        private struct JoinFillScope
        {
            public UIntPtr Ai;
            public int Want;
            public int Generation;
            public float Adjusted;
            public bool KeyIssued;
        }

        internal static bool EnsureJoinCacheArmed()
        {
            if (_joinCacheArmAttempted) return _joinCacheReady;
            _joinCacheArmAttempted = true;
            try
            {
                if (_joinReady
                    && Match(0x68e680, 0x48,0x8b,0xc4,0x53,0x48,0x81,0xec,0xe0,0,0,0,0x48,0x89,0x70,0xf0,0x44,0x0f,0xb6,0xc2,0x48,0x89,0x78,0xe8)
                    && Match(0x69634b, 0xe8,0x30,0x83,0xff,0xff)
                    && Match(0x6a787c, 0xe8,0xff,0x6d,0xfe,0xff)
                    && Match(0x68e8dc, 0xe8,0xbf,0x35,0,0,0x0f,0x28,0xd0,0x41,0x0f,0x2f,0xd0,0x77,0x09,0x41,0x3b,0xf6)
                    && Match(0x68e9a5, 0x0f,0x2f,0x10,0x73,0x0d,0xff,0xc2,0x49,0xff,0xc0,0x48,0x83,0xc0,0x3c,0x3b,0xd1,0x7c,0xee)
                    && Match(0x68ea82, 0xf3,0x0f,0x11,0x74,0x1a,0x04,0xf3,0x0f,0x11,0x54,0x1a,0x08)
                    && Match(0x68eb5a, 0x44,0x39,0xa3,0xe8,0x1b,0,0))
                {
                    IntPtr image = NativeTargetGuard.NativeBase;
                    _joinFillEntry = JoinFill;
                    _joinFillHook = LocalHook.Create(image + JoinFillRva, _joinFillEntry, null);
                    _joinFillOriginal = (JoinFillFn)Marshal.GetDelegateForFunctionPointer(_joinFillHook.HookBypassAddress, typeof(JoinFillFn));
                    _joinFillHook.ThreadACL.SetExclusiveACL(Array.Empty<int>());
                    _joinCacheReady = true;
                }
            }
            catch (Exception) { }
            CombatAiLog.Log(_joinCacheReady ? "[THJOINCACHE] ready bounded native cache admission"
                : "[THJOINCACHE] unavailable; spread-join baseline only");
            return _joinCacheReady;
        }

        private static bool JoinReturnAddressMatches(int expected)
        {
            try
            {
                IntPtr ret = HookRuntimeInfo.ReturnAddress;
                return ret != IntPtr.Zero && ret.ToInt64() - _baseAddress == expected;
            }
            catch (Exception) { return false; }
        }

        private static int FindJoinCacheHint(byte* p, byte* self, byte* mission, int idx, int team,
            int count, JoinSnapshot snapshot, int current)
        {
            if (!snapshot.TeamMembers.TryGetValue(team, out int[] members) || members.Length < 2) return -1;
            int* nearby = stackalloc int[JoinFillLimit];
            byte** nearbyAgents = stackalloc byte*[JoinFillLimit];
            int nearCount = 0;
            for (int id = 0; id < count && nearCount < JoinFillLimit; id++)
            {
                if (id == idx) continue;
                byte* candidate = NativeTargetScoring.ActiveRecord(mission, count, id);
                if (candidate == null || !TryJoinDistance(self, candidate, out float d2)) continue;
                if (CacheCandidateReason(p, id) != null) continue;
                nearby[nearCount] = id;
                nearbyAgents[nearCount] = candidate;
                nearCount++;
            }
            if (nearCount == 0) return -1;

            int hint = -1;
            float hintD2 = float.PositiveInfinity;
            bool victimTrigger = false;
            lock (_joinGate)
            {
                JoinSnapshot lockedSnapshot = _joinSnapshot;
                if (lockedSnapshot == null || lockedSnapshot.Generation != snapshot.Generation
                    || !JoinActorValid(p, idx, lockedSnapshot)
                    || JoinEffectiveTarget(p) != current || JoinHandoff(p)) return -1;
                for (int i = 0; i < nearCount; i++)
                {
                    int id = nearby[i];
                    byte* candidate = NativeTargetScoring.ActiveRecord(mission, count, id);
                    if (candidate == null || candidate != nearbyAgents[i]) continue;
                    if (!TryJoinDistance(self, candidate, out float liveD2)) continue;
                    int claims = CountJoinClaimsLocked(mission, lockedSnapshot, team, id, idx,
                        lockedSnapshot.Generation, id == current, out int other, out bool unstable);
                    if (!unstable && ShouldRedirect(id, current, idx, claims, other)) victimTrigger = true;
                    if (id != current && claims == 0 && BetterJoinCandidate(liveD2, id, hintD2, hint))
                    {
                        hint = id;
                        hintD2 = liveD2;
                    }
                }
                return victimTrigger ? hint : -1;
            }
        }

        private static void JoinFill(UIntPtr ai, byte full)
        {
            bool callerOk = JoinReturnAddressMatches(JoinFillCaller);
            byte* p = (byte*)ai.ToPointer();
            int idx = AgentIndex(p);
            JoinSnapshot snapshot = null;
            int current = -1, hint = -1;
            bool useHint = false;
            try
            {
                snapshot = _joinSnapshot;
                if (_joinCacheReady && callerOk && JoinConfigEnabled && NativeTargetScoring.SpreadJoinCacheTest
                    && JoinActorValid(p, idx, snapshot)
                    && p[0x1820] != 0 && *(int*)(p + 0x1be4) == 0 && !JoinHandoff(p))
                {
                    byte* self = *(byte**)p;
                    byte* mission = *(byte**)(p + 0x14d8);
                    if (self != null && mission != null)
                    {
                        int count = *(int*)(mission + 0x62da44);
                        if (count > 0 && count <= JoinFillLimit)
                        {
                            int team = *(int*)(self + 0xb60);
                            current = JoinEffectiveTarget(p);
                            try
                            {
                                hint = FindJoinCacheHint(p, self, mission, idx, team, count, snapshot, current);
                            }
                            catch (Exception) { hint = -1; }
                            useHint = hint >= 0;
                        }
                    }
                }
            }
            catch (Exception) { useHint = false; }

            if (!useHint)
            {
                _joinFillOriginal(ai, full);
                return;
            }

            JoinFillScope prior = _joinFillScope;
            _joinFillScope = new JoinFillScope
            {
                Ai = ai,
                Want = hint,
                Generation = snapshot.Generation,
                Adjusted = 0f,
                KeyIssued = false
            };
            try
            {
                _joinFillOriginal(ai, 1);
            }
            finally
            {
                JoinFillScope finished = _joinFillScope;
                _joinFillScope = prior;
                if (finished.KeyIssued)
                {
                    bool restored = false;
                    float trueAdjusted = finished.Adjusted;
                    try
                    {
                        restored = NativeCacheAdmission.Restore(p + 0x1824, *(int*)(p + 0x1be4),
                            finished.Want, current, trueAdjusted);
                    }
                    catch (Exception) { }
                    if (restored && Interlocked.Increment(ref _joinCacheLogCount) <= 16)
                    {
                        try
                        {
                            CombatAiLog.Log($"[THJOINCACHE] agent=#{idx} preferred-slot-for=#{finished.Want} adjusted={trueAdjusted:G6}");
                        }
                        catch (Exception) { }
                    }
                }
            }
        }

        internal static bool TryJoinCacheScore(UIntPtr aiComp, int candIdx, float baseScore, float adjusted, out float key)
        {
            key = 0f;
            JoinFillScope scope = _joinFillScope;
            if (scope.Ai != aiComp || scope.Want != candIdx || scope.KeyIssued
                || !JoinConfigEnabled || !NativeTargetScoring.SpreadJoinCacheTest
                || _joinSnapshot?.Generation != scope.Generation
                || !(baseScore > 0f && baseScore < float.PositiveInfinity)
                || !(adjusted > 0f && adjusted < float.MaxValue)) return false;
            if (!JoinReturnAddressMatches(JoinFillScoreCaller)) return false;

            byte* p = (byte*)aiComp.ToPointer();
            int idx = AgentIndex(p);
            byte* self = *(byte**)p;
            byte* mission = *(byte**)(p + 0x14d8);
            if (self == null || mission == null) return false;
            int count = *(int*)(mission + 0x62da44);
            byte* candidate = NativeTargetScoring.ActiveRecord(mission, count, candIdx);
            int team = *(int*)(self + 0xb60);
            if (candidate == null || *(int*)(candidate + 0xb60) == team
                || !TryJoinDistance(self, candidate, out _)) return false;

            lock (_joinGate)
            {
                JoinSnapshot snapshot = _joinSnapshot;
                if (snapshot == null || snapshot.Generation != scope.Generation
                    || !JoinActorValid(p, idx, snapshot)
                    || NativeTargetScoring.ActiveRecord(mission, count, candIdx) != candidate
                    || CountJoinClaimsLocked(mission, snapshot, team, candIdx, idx,
                        scope.Generation, false, out _, out _) != 0) return false;
            }

            _joinFillScope.Adjusted = adjusted;
            _joinFillScope.KeyIssued = true;
            key = float.MaxValue;
            return true;
        }
    }
}
