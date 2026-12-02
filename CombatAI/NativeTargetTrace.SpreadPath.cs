using System;
using System.Runtime.InteropServices;

namespace CombatAI
{
    internal static unsafe partial class NativeTargetTrace
    {
        private const int SpreadNavCheckRva = 0x6afd40;
        private const int SpreadPathOffset = 0x10;
        private const int SpreadPathSize = 0x2c;
        private const int SpreadPathCost = 0x24;
        private const int SpreadPathState = 0x28;
        private static bool _spreadPrepAttempted;
        private static volatile bool _spreadPrepReady;
        private static SpreadNavCheckFn _spreadNavCheck;

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate float SpreadNavCheckFn(IntPtr pathRecord, byte force, IntPtr self, IntPtr candidate, float refreshAge);

        internal static bool EnsureSpreadPathArmed()
        {
            if (_spreadPrepAttempted) return _spreadPrepReady;
            _spreadPrepAttempted = true;
            try
            {
                if (_spreadTraceArmed
                    && Match(0x693b96, 0x8b,0x44,0x3b,0x38,0x85,0xc0,0x75,0x3e,0x48,0x63,0x04,0x3b,0x33,0xd2,0x4c,0x8b,0x8f,0xd8,0x14,0,0,0x48,0x69,0xc8,0x60,0x0c,0,0,0xf3,0x0f,0x11,0x4c,0x24,0x20,0x49,0x81,0xc1,0x50,0x2d,0,0,0x4c,0x03,0xc9,0x48,0x8d,0x4f,0x10,0x48,0x03,0xcb,0xe8,0x72,0xc1,0x01,0)
                    && Match(SpreadNavCheckRva, 0x48,0x89,0x5c,0x24,8,0x57,0x48,0x83,0xec,0x70,0x49,0x8b,0xf9,0x4d,0x8b,0xd8,0x48,0x8b,0xd9,0x84,0xd2,0x75,0x47,0xf3,0x0f,0x10,0x9c,0x24,0xa0,0,0,0,0x4d,0x8b,0xc1,0x49,0x8b,0xd3,0xe8,0x45,0xb0,0xfd,0xff)
                    && Match(0x68adb0, 0x83,0x79,0x28,0,0x4c,0x8b,0xc9,0x0f,0x84,0xc8,0,0,0)
                    && Match(0x6afdf1, 0xf3,0x0f,0x11,0x03,0x41,0x0f,0x10,0x01,0x0f,0x11,0x43,0x04,0x0f,0x10,0x02,0x0f,0x11,0x43,0x14)
                    && Match(0x6afe04, 0x49,0x8b,0x83,0xb8,0x0a,0,0,0x4c,0x8b,0x87,0xb8,0x0b,0,0,0x48,0x8b,0x48,0x18,0x49,0x8b,0x43,0x20,0x48,0x81,0xc1,0xa0,0x2d,0,0,0xf3,0x0f,0x10,0x80,0xd0,0x01,0,0,0xf3,0x0f,0x11,0x44,0x24,0x28,0x48,0x89,0x54,0x24,0x20,0x49,0x8b,0x93,0xb8,0x0b,0,0)
                    && Match(0x6afe3b, 0xe8,0,0xca,0xe2,0xff,0x0f,0x2f,0x05,0x5d,0x06,0x48,0,0x73,0x1f,0x0f,0x28,0x74,0x24,0x60,0xf3,0x0f,0x11,0x43,0x24,0xc7,0x43,0x28,1,0,0,0))
                {
                    IntPtr image = NativeTargetGuard.NativeBase;
                    _spreadNavCheck = (SpreadNavCheckFn)Marshal.GetDelegateForFunctionPointer(image + SpreadNavCheckRva, typeof(SpreadNavCheckFn));
                    _spreadPrepReady = true;
                }
            }
            catch (Exception) { }
            CombatAiLog.Log(_spreadPrepReady ? "[THSPREADPATH] armed; native navmesh_check on one cached candidate, no rescore"
                : "[THSPREADPATH] layout mismatch; native targeting unchanged");
            return _spreadPrepReady;
        }

        private static bool SameSpreadPathPoint(byte* snapshot, byte* motion)
            => *(int*)snapshot == *(int*)(motion + 0xc)
                && *(int*)(snapshot + 4) == *(int*)(motion + 0x10)
                && *(int*)(snapshot + 8) == *(int*)(motion + 0x14);

        private static bool TryPrepareSpreadPath(byte* p, byte* self, byte* candidate, byte* rec,
            int idx, int current, int want, out float cost, out string outcome, bool join = false, byte* prepared = null)
        {
            cost = float.NaN;
            outcome = "path-unavailable";
            byte* live = rec + SpreadPathOffset;
            if (!_spreadPrepReady || *(int*)rec != want || *(int*)(live + SpreadPathState) != 0) return false;
            if (join)
            {
                if (!JoinActorValid(p, idx, _joinSnapshot)) return false;
            }
            else if (!SpreadEvalActive(idx) || !NativeTargetScoring.SpreadPathTest) return false;
            byte* mission = *(byte**)(p + 0x14d8);
            if (mission == null || mission != *(byte**)(self + 0xab8) || mission != *(byte**)(candidate + 0xab8)
                || NativeTargetScoring.ActiveRecord(mission, *(int*)(mission + 0x62da44), want) != candidate
                || CacheCandidateReason(p, want) != null)
            {
                outcome = "path-context-changed";
                return false;
            }
            byte* scene = *(byte**)(mission + 0x18);
            if (scene == null || *(long*)(scene + 0x3220) <= *(long*)(scene + 0x3218))
            {
                outcome = "path-no-nav";
                return false;
            }
            byte* from = *(byte**)(self + 0x20), to = *(byte**)(candidate + 0x20);
            IntPtr fromFace = *(IntPtr*)(self + 0xbb8), toFace = *(IntPtr*)(candidate + 0xbb8);
            if (from == null || to == null || fromFace == IntPtr.Zero || toFace == IntPtr.Zero)
            {
                outcome = "path-no-endpoint";
                return false;
            }
            float radius = *(float*)(from + 0x1d0);
            if (!(radius > 0f && radius < float.PositiveInfinity))
            {
                outcome = "path-invalid-radius";
                return false;
            }

            // A failed native check mutates only the scratch path record.
            byte* scratch = stackalloc byte[SpreadPathSize];
            Buffer.MemoryCopy(live, scratch, SpreadPathSize, SpreadPathSize);
            _spreadNavCheck((IntPtr)scratch, 0, (IntPtr)self, (IntPtr)candidate, 3f);
            cost = *(float*)(scratch + SpreadPathCost);
            float checkedAt = *(float*)scratch;
            if (*(int*)(scratch + SpreadPathState) != 1 || !(cost >= 0f && cost < 1e30f)
                || !(checkedAt >= 0f && checkedAt < float.PositiveInfinity))
            {
                outcome = "path-native-rejected";
                return false;
            }

            bool contextChanged;
            if (join)
            {
                contextChanged = !JoinActorValid(p, idx, _joinSnapshot) || prepared == null
                    || *(byte**)p != self || *(byte**)(p + 0x14d8) != mission
                    || *(int*)rec != want || *(int*)(live + SpreadPathState) != 0
                    || NativeTargetScoring.ActiveRecord(mission, *(int*)(mission + 0x62da44), want) != candidate
                    || CacheCandidateReason(p, want) != null
                    || *(byte**)(self + 0x20) != from || *(byte**)(candidate + 0x20) != to
                    || *(IntPtr*)(self + 0xbb8) != fromFace || *(IntPtr*)(candidate + 0xbb8) != toFace
                    || !SameSpreadPathPoint(scratch + 4, from) || !SameSpreadPathPoint(scratch + 0x14, to);
            }
            else
            {
                contextChanged = !SpreadEvalActive(idx) || !NativeTargetScoring.SpreadPathTest
                    || *(byte**)p != self || *(byte**)(p + 0x14d8) != mission
                    || *(int*)rec != want || *(int*)(live + SpreadPathState) != 0
                    || NativeTargetScoring.ActiveRecord(mission, *(int*)(mission + 0x62da44), want) != candidate
                    || !NativeTargetScoring.TryGetSpreadCover(p, self, idx, out int stillCurrent, out _) || stillCurrent != current
                    || !NativeTargetScoring.TryGetSpreadDistance(self, candidate, idx, want, out _, out _)
                    || CacheCandidateReason(p, want) != null
                    || *(byte**)(self + 0x20) != from || *(byte**)(candidate + 0x20) != to
                    || *(IntPtr*)(self + 0xbb8) != fromFace || *(IntPtr*)(candidate + 0xbb8) != toFace
                    || !SameSpreadPathPoint(scratch + 4, from) || !SameSpreadPathPoint(scratch + 0x14, to);
            }
            if (contextChanged)
            {
                outcome = "path-context-changed";
                return false;
            }

            if (join)
            {
                Buffer.MemoryCopy(scratch, prepared, SpreadPathSize, SpreadPathSize);
            }
            else
            {
                // Preserve scores and publish the helper's path state after the rest of its result.
                Buffer.MemoryCopy(scratch, live, SpreadPathCost + sizeof(float), SpreadPathCost + sizeof(float));
                *(int*)(live + SpreadPathState) = *(int*)(scratch + SpreadPathState);
            }
            outcome = "path-validated";
            return true;
        }
    }
}
