using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace CombatAI
{
    internal static unsafe partial class NativeTargetTrace
    {
        private const int SpreadPathRva = 0x4dc840;
        private static volatile bool _spreadTraceArmed;
        private static bool _spreadPathAttempted;
        private static SpreadPathFn _spreadPath;

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate float SpreadPathFn(IntPtr pathContext, IntPtr selfFace, IntPtr otherFace,
            IntPtr selfPos, IntPtr otherPos, float radius, float limit);

        internal static bool EnsureSpreadEvaluatorArmed()
        {
            EnsureArmed();
            if (!_spreadTraceArmed || _enemy == null) return false;
            if (_spreadPathAttempted) return _spreadPath != null;
            _spreadPathAttempted = true;
            try
            {
                if (Match(SpreadPathRva, 0x40,0x55,0x53,0x56,0x57,0x48,0x8d,0xac,0x24,0xa8,0xef,0xff,0xff,0xb8,0x58,0x11,0,0,0xe8,0xd9,0xe4,0x4f,0,0x48,0x2b,0xe0)
                    && Match(0x69375b, 0x49,0x8b,0x82,0xb8,0x0a,0,0,0x4c,0x8b,0x85,0xb8,0x0b,0,0,0x48,0x8b,0x48,0x18,0x49,0x8b,0x42,0x20,0x48,0x81,0xc1,0xa0,0x2d,0,0,0xf3,0x0f,0x10,0x80,0xd0,0x01,0,0,0xf3,0x0f,0x11,0x44,0x24,0x28,0x48,0x89,0x54,0x24,0x20,0x49,0x8b,0x92,0xb8,0x0b,0,0,0xe8,0xa9,0x90,0xe4,0xff)
                    && Match(0x69362c, 0x48,0x8b,0x81,0x20,0x32,0,0,0x48,0x2b,0x81,0x18,0x32,0,0,0x48,0xc1,0xf8)
                    && Match(0x696469, 0xe8,0xa2,0xce,0xff,0xff,0x48,0x8b,0x10,0x49,0x89,0x55,0,0x45,0x84,0xff)
                    && Match(0x6964a2, 0x83,0xbc,0x19,0x5c,0x18,0,0,0x01))
                    _spreadPath = (SpreadPathFn)Marshal.GetDelegateForFunctionPointer(NativeTargetGuard.NativeBase + SpreadPathRva, typeof(SpreadPathFn));
            }
            catch (Exception) { }
            CombatAiLog.Log(_spreadPath == null ? "[THSPREADEVAL] layout mismatch; native targeting unchanged"
                : "[THSPREADEVAL] armed; prefer native path-state-1 only; state-0 path probes are read-only");
            return _spreadPath != null;
        }

        private static string ProbeSpreadPath(byte* self, byte* candidate, out float cost)
        {
            cost = float.NaN;
            byte* mission = *(byte**)(self + 0xab8);
            byte* scene = mission == null ? null : *(byte**)(mission + 0x18);
            if (scene == null || *(long*)(scene + 0x3220) <= *(long*)(scene + 0x3218)) return "probe-no-nav";
            IntPtr fromFace = *(IntPtr*)(self + 0xbb8), toFace = *(IntPtr*)(candidate + 0xbb8);
            byte* selfMotion = *(byte**)(self + 0x20), candMotion = *(byte**)(candidate + 0x20);
            if (selfMotion == null || candMotion == null || fromFace == IntPtr.Zero || toFace == IntPtr.Zero) return "probe-no-face";
            float radius = *(float*)(selfMotion + 0x1d0);
            if (!(radius > 0f && radius < float.PositiveInfinity)) return "probe-invalid-radius";
            cost = _spreadPath((IntPtr)(scene + 0x2da0), fromFace, toFace, (IntPtr)(selfMotion + 0xc),
                (IntPtr)(candMotion + 0xc), radius, 20f);
            return cost >= 0f && cost < 1e30f ? "probe-pass-state0" : "probe-failed";
        }

        private static bool SpreadEvalActive(int idx) => CombatAiState.TargetHookTest && CombatAiState.GfTargetHook
            && CombatAiState.GroupFightMode && GroupLineup.Phase == GroupLineup.Ph.Fight
            && NativeTargetScoring.SpreadEvaluatorTest && NativeTargetScoring.ReadTestDemand(idx) == NativeTargetScoring.SpreadParticipant;

        private static IntPtr EvalSpread(UIntPtr ai, byte* p, int idx, IntPtr pair, float range, IntPtr distance, IntPtr aux)
        {
            IntPtr result = _evalOriginal(ai, pair, range, distance, aux);
            try
            {
                if (_spreadPath == null || result == IntPtr.Zero || result != pair || !SpreadEvalActive(idx)) return result;
                int count = *(int*)(p + 0x1be4);
                int* pick = (int*)result.ToPointer();
                int nativePick = pick[0], nativeSlot = pick[1];
                byte* self = *(byte**)p;
                if (self == null || count <= 0 || count > 16 || nativeSlot < 0 || nativeSlot >= count
                    || *(int*)(p + 0x1824 + nativeSlot * 0x3c) != nativePick
                    || !NativeTargetScoring.TryGetSpreadCover(p, self, idx, out int current, out int stays)) return result;
                byte* mission = *(byte**)(p + 0x14d8);
                if (mission == null) return result;
                int agentCount = *(int*)(mission + 0x62da44);
                bool trace = Volatile.Read(ref EvalLines[idx]) < Budget;
                int best = -1, uncheckedSlot = -1, nearby = 0, nonPositive = 0, failed = 0;
                float bestD2 = float.PositiveInfinity, uncheckedD2 = float.PositiveInfinity;
                for (int slot = 0; slot < count; slot++)
                {
                    byte* rec = p + 0x1824 + 0x3c * slot;
                    int candidateIdx = *(int*)rec;
                    if (candidateIdx == current) continue;
                    byte* candidate = NativeTargetScoring.ActiveRecord(mission, agentCount, candidateIdx);
                    if (candidate == null || !NativeTargetScoring.TryGetSpreadDistance(self, candidate, idx, candidateIdx, out _, out float d2)) continue;
                    nearby++;
                    float raw = *(float*)(rec + 4), adjusted = *(float*)(rec + 8);
                    if (!(raw > 0f && raw < float.PositiveInfinity && adjusted > 0f && adjusted < float.PositiveInfinity)) { nonPositive++; continue; }
                    if (CacheCandidateReason(p, candidateIdx) != null) continue;
                    float cost = *(float*)(rec + 0x34);
                    int state = *(int*)(rec + 0x38);
                    if (state == 1 && cost >= 0f && cost < 1e30f && d2 < bestD2) { best = slot; bestD2 = d2; }
                    if (state == 0 && d2 < uncheckedD2) { uncheckedSlot = slot; uncheckedD2 = d2; }
                    if (state == 2) failed++;
                }
                bool preparePath = NativeTargetScoring.SpreadPathTest;
                string path = "none";
                int want = -1, probe = -1;
                float probeCost = float.NaN;
                string outcome = nativePick != current ? "native-switch" : "no-eligible-cached";
                if (nativePick == current && best >= 0)
                {
                    byte* rec = p + 0x1824 + 0x3c * best;
                    want = *(int*)rec;
                    if (SpreadEvalActive(idx)) outcome = TryPrefer(p, want, best, rec, result, pair, distance, aux);
                }
                else if (nativePick == current && uncheckedSlot >= 0 && (preparePath || trace) && SpreadEvalActive(idx))
                {
                    byte* rec = p + 0x1824 + 0x3c * uncheckedSlot;
                    probe = *(int*)rec;
                    byte* record = NativeTargetScoring.ActiveRecord(mission, agentCount, probe);
                    if (record != null)
                    {
                        if (!preparePath) outcome = ProbeSpreadPath(self, record, out probeCost);
                        else if (distance != IntPtr.Zero && aux != IntPtr.Zero)
                        {
                            bool usable = TryPrepareSpreadPath(p, self, record, rec, idx, current, probe, out probeCost, out path);
                            outcome = path;
                            if (usable && SpreadEvalActive(idx) && NativeTargetScoring.SpreadPathTest)
                            {
                                want = probe;
                                outcome = TryPrefer(p, want, uncheckedSlot, rec, result, pair, distance, aux);
                            }
                        }
                    }
                }
                if (trace && Interlocked.Increment(ref EvalLines[idx]) <= Budget)
                    CombatAiLog.Log($"[THSPREADEVAL] agent=#{idx} from=#{current} stays=#{stays} n={count} nearbyCached={nearby} " +
                        $"nonPositive={nonPositive} pathFailed={failed} nativePick=#{nativePick} nativeSlot={nativeSlot} " +
                        $"want=#{want} pick=#{pick[0]} slot={pick[1]} probe=#{probe} probeCost={probeCost:G6} path={path} outcome={outcome}");
            }
            catch (Exception) { }
            return result;
        }
    }
}
