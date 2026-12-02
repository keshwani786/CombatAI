using System;
using System.Threading;
using TaleWorlds.Library;

namespace CombatAI
{
    public static partial class NativeTargetScoring
    {
        internal const int SpreadParticipant = -2;
        internal enum SpreadMode { Off, Score, Eval, Path, Join, JoinCache, JoinSwap }
        internal static volatile SpreadMode CurrentSpreadMode;
        internal static bool SpreadTest => CurrentSpreadMode != SpreadMode.Off;
        internal static bool SpreadEvaluatorTest => CurrentSpreadMode is SpreadMode.Eval or SpreadMode.Path;
        internal static bool SpreadPathTest => CurrentSpreadMode == SpreadMode.Path;
        internal static bool SpreadJoinTest => CurrentSpreadMode is SpreadMode.Join or SpreadMode.JoinCache or SpreadMode.JoinSwap;
        internal static bool SpreadJoinCacheTest => CurrentSpreadMode is SpreadMode.JoinCache or SpreadMode.JoinSwap;
        internal static bool SpreadJoinSwapTest => CurrentSpreadMode == SpreadMode.JoinSwap;
        private static volatile bool _spreadVerified;
        private static bool _spreadAttempted;

        internal static bool EnsureSpreadReady()
        {
            if (!Armed || _sigFallback || _addrScore != NativeTargetGuard.NativeBase + ScoreRvaHint) return false;
            if (_spreadAttempted) return _spreadVerified;
            _spreadAttempted = true;
            _spreadVerified =
                NativeTargetTrace.Match(0x6e1954, 0x8b,0x92,0x5c,0x22,0,0,0xeb,0x06,0x8b,0x92,0x04,0x15,0,0)
                && NativeTargetTrace.Match(0x68e850, 0x48,0x8b,0xab,0xd8,0x14,0,0,0x48,0x8b,0x3b,0x48,0x81,0xc5,0x50,0x2d,0,0,0x48,0x63,0xc1,0x48,0x69,0xc8,0x60,0x0c,0,0)
                && NativeTargetTrace.Match(0x68e730, 0x44,0x8b,0xa0,0x44,0xda,0x62,0)
                && NativeTargetTrace.Match(0x68e881, 0x83,0xbd,0x60,0x05,0,0,1,0x0f,0x85,0x3b,0x02,0,0,0x8b,0x75,0x10)
                && NativeTargetTrace.Match(0x693d7f, 0x4c,0x8b,0x92,0x88,0x08,0,0,0xbf,0xff,0xff,0xff,0xff,0x48,0x8b,0x99,0xd8,0x14,0,0,0x45,0x33,0xc0,0x44,0x8b,0xcf,0x49,0x81,0xc2,0x44,0x01,0,0)
                && NativeTargetTrace.Match(0x5e127a, 0xff,0x84,0x33,0x78,0x35,0,0)
                && NativeTargetTrace.Match(0x5e15ee, 0xff,0x84,0x33,0x7c,0x35,0,0)
                && NativeTargetTrace.Match(0x693c3b, 0xf3,0x0f,0x10,0x81,0xb0,0x09,0,0)
                && NativeTargetTrace.Match(0x5d68f2, 0x44,0x8b,0x99,0x60,0x0b,0,0)
                && NativeTargetTrace.Match(0x68fe8c, 0x48,0x8b,0x42,0x20,0x48,0x8b,0xf9,0x48,0x8b,0xda,0x0f,0xb6,0x48,0x40)
                && NativeTargetTrace.Match(0x68e7c2, 0x41,0x0f,0x10,0x43,0x0c,0x0f,0x11,0x44,0x24,0x48,0x48,0x8b);
            CombatAiLog.Log(_spreadVerified ? "[THSPREAD] native score rule armed" : "[THSPREAD] native layout mismatch; vanilla scoring only");
            return _spreadVerified;
        }

        private static unsafe int EffectiveTarget(byte* ai) => *(int*)(ai + (ai[0x2258] != 0 ? 0x225c : 0x1504));

        internal static unsafe byte* ActiveRecord(byte* mission, int count, int idx)
        {
            if (idx < 0 || idx >= count || *(short*)(mission + 0x62ca50 + 2 * idx) < 0) return null;
            byte* record = mission + 0x2d50 + 0xc60 * idx;
            return *(int*)(record + 0x10) == idx && *(int*)(record + 0x560) == 1 ? record : null;
        }

        internal static unsafe bool TryGetSpreadCover(byte* ai, byte* self, int selfIdx, out int currentIdx, out int stays)
        {
            currentIdx = EffectiveTarget(ai);
            stays = -1;
            // Pending and committed must agree: do not start a peel during a native handoff.
            if (currentIdx != *(int*)(ai + 0x1504)) return false;
            byte* mission = *(byte**)(ai + 0x14d8);
            if (mission == null) return false;
            int count = *(int*)(mission + 0x62da44);
            byte* current = ActiveRecord(mission, count, currentIdx);
            if (current == null || *(int*)(current + 0x828) != 2) return false;
            byte* currentAi = *(byte**)(current + 0x888);
            if (currentAi == null) return false;

            int team = *(int*)(self + 0xb60);
            if (team < 0 || *(int*)(current + 0xb60) == team) return false;
            bool selfRegistered = false;
            for (int slot = 0; slot < 4; slot++)
            {
                int otherIdx = *(int*)(currentAi + 0x144 + 8 * slot);
                if (otherIdx == selfIdx) { selfRegistered = true; continue; }
                if (otherIdx < 0 || otherIdx >= selfIdx) continue;
                byte* other = ActiveRecord(mission, count, otherIdx);
                if (other == null || *(int*)(other + 0xb60) != team) continue;
                byte* otherAi = *(byte**)(other + 0x888);
                if (otherAi != null && *(int*)(otherAi + 0x1504) == currentIdx && EffectiveTarget(otherAi) == currentIdx)
                    stays = otherIdx;
            }
            return selfRegistered && stays >= 0;
        }

        internal static unsafe bool TryGetSpreadDistance(byte* self, byte* candidate, int selfIdx, int candIdx, out float reach, out float d2)
        {
            reach = d2 = 0;
            if (candIdx == selfIdx || *(int*)(self + 0x560) != 1 || *(int*)(candidate + 0x560) != 1
                || *(int*)(self + 0xb60) == *(int*)(candidate + 0xb60)
                || *(int*)(candidate + 0x828) != 0 || *(int*)(candidate + 0x82c) != 0) return false;
            float r = *(float*)(self + 0x9b0);
            if (!(r > 0f && r <= 10f)) return false;
            byte* selfMotion = *(byte**)(self + 0x20), candMotion = *(byte**)(candidate + 0x20);
            if (selfMotion == null || candMotion == null) return false;
            float dx = *(float*)(candMotion + 0xc) - *(float*)(selfMotion + 0xc);
            float dy = *(float*)(candMotion + 0x10) - *(float*)(selfMotion + 0x10);
            reach = r;
            d2 = dx * dx + dy * dy;
            return d2 <= 4f * r * r;
        }

        private static unsafe float SpreadScore(byte* ai, byte* self, byte* candidate, int selfIdx, int candIdx, float score)
        {
            if (!_spreadVerified || !CombatAiState.GroupFightMode || GroupLineup.Phase != GroupLineup.Ph.Fight
                || !(score > 0f && score <= float.MaxValue / 4f)
                || !TryGetSpreadDistance(self, candidate, selfIdx, candIdx, out float reach, out float d2)
                || !TryGetSpreadCover(ai, self, selfIdx, out int currentIdx, out int stays) || currentIdx == candIdx) return score;

            float preferred = score * 4f;
            if (Volatile.Read(ref _testScoreLines[selfIdx]) < 8
                && Interlocked.Increment(ref _testScoreLines[selfIdx]) <= 8)
                CombatAiLog.Log($"[THSPREAD] agent=#{selfIdx} from=#{currentIdx} stays=#{stays} cand=#{candIdx} " +
                    $"dist={MathF.Sqrt(d2):F2} reach={reach:F2} score={score:G6} returned={preferred:G6}");
            return preferred;
        }
    }
}
