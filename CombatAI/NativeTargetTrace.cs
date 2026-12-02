using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using EasyHook;

namespace CombatAI
{
    // Isolated targethooktest hooks. The evaluator can replace its output tuple
    // with an eligible cached pick; the staging hook only observes.
    // Spread-path can also refresh one existing record using native validation.
    // No hook writes directly to the AI target bank or movement state.
    internal static unsafe partial class NativeTargetTrace
    {
        private const int EvalRva = 0x693310;
        private const int StageRva = 0x6a8910;
        private const int MaxAgents = 2048;
        private const int Budget = 48;
        private static readonly int[] EvalLines = new int[MaxAgents];
        private static readonly int[] StageLines = new int[MaxAgents];
        internal static volatile bool PreferEvaluatorPick;
        private static bool _attempted;
        private static long _baseAddress, _sequence;
        private static LocalHook _evalHook, _stageHook;
        private static EvalFn _evalEntry, _evalOriginal;
        private static StageFn _stageEntry, _stageOriginal;
        private static EnemyFn _enemy;

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate IntPtr EvalFn(UIntPtr ai, IntPtr pair, float range, IntPtr distance, IntPtr aux);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void StageFn(UIntPtr ai, IntPtr pair, float value);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate byte EnemyFn(IntPtr owner, IntPtr candidate);

        // Only scores for the same owner and demand on this native worker belong to this eval.
        private struct EvalScope
        {
            public UIntPtr Ai;
            public int Want, ScoreHits;
            public long Id;
            public float LastReturn;
        }
        [ThreadStatic] private static EvalScope _scope;

        internal static void ResetBudget(int idx)
        {
            Interlocked.Exchange(ref EvalLines[idx], 0);
            Interlocked.Exchange(ref StageLines[idx], 0);
            Interlocked.Exchange(ref BasicLines[idx], 0);
        }

        internal static long RecordScore(UIntPtr ai, int want, float returned)
        {
            if (_scope.Id == 0 || _scope.Ai != ai || _scope.Want != want) return 0;
            _scope.ScoreHits++;
            _scope.LastReturn = returned;
            return _scope.Id;
        }

        // Verify the two entry points, the evaluator's score calls and output layout,
        // and the staging bank writes before enabling the 1.5.7-only trace.
        internal static bool Match(int rva, params byte[] expected)
        {
            byte[] text = NativeTargetGuard.TextBuffer;
            int at = rva - NativeTargetGuard.TextRva;
            if (text == null || at < 0 || at > text.Length - expected.Length) return false;
            for (int i = 0; i < expected.Length; i++)
                if (text[at + i] != expected[i]) return false;
            return true;
        }

        private static void ConfigureEvalPreference(IntPtr image)
        {
            try
            {
                if (Match(0x5d68b0, 0xf6,0x81,0x64,0x05,0,0,0x01,0x4c,0x8b,0xc9,0x74,0x36,0x48,0x63,0x81,0x58,0x05,0,0,0x85)
                    && Match(0x68e730, 0x44,0x8b,0xa0,0x44,0xda,0x62,0)
                    && Match(0x693c75, 0x48,0x63,0x42,0xc8,0x48,0x69,0xc8,0x60,0x0c,0,0,0x42,0x83,0xbc,0x09,0xb0,0x32,0,0,0x01,0x75,0x0b,0x83,0x3a)
                    && Match(0x693cfc, 0x48,0x8b,0x84,0x24,0xd8,0x01,0,0,0x4c,0x8d,0x9c,0x24,0x78,0x01,0,0,0xf3,0x0f,0x11,0,0x48,0x8b,0x84,0x24,0xe0,0x01,0,0,0xf3,0x0f,0x11,0x10,0x49,0x8b,0xc4))
                    _enemy = (EnemyFn)Marshal.GetDelegateForFunctionPointer(image + 0x5d68b0, typeof(EnemyFn));
            }
            catch (Exception) { } // Leave the existing score test and diagnostic hooks available.
            CombatAiLog.Log(_enemy == null ? "[THNATIVE] evaluator preference unavailable; score only."
                : "[THNATIVE] evaluator preference available (cached path-state-1 candidates only).");
        }

        private static string CacheCandidateReason(byte* ai, int want)
        {
            if (_enemy == null) return "unavailable";
            byte* mission = *(byte**)(ai + 0x14d8);
            if (mission == null || want < 0 || want >= *(int*)(mission + 0x62da44)) return "invalid-index";
            byte* candidate = mission + 0x2d50 + 0xc60 * want;
            byte* self = *(byte**)ai;
            if (self == null || *(int*)(candidate + 0x10) != want || *(int*)(candidate + 0x560) != 1
                || *(int*)(candidate + 0x558) >= 0 || (*(uint*)(candidate + 0x564) & 0x8000000) != 0)
                return "no-longer-eligible";
            int terrain = Terrain(candidate);
            if (Terrain(self) != 1 || terrain < 0 || (*(int*)(candidate + 0x568) == 1 ? terrain != 1 : terrain > 1))
                return "no-longer-eligible";
            if (_enemy((IntPtr)self, (IntPtr)candidate) == 0) return "no-longer-hostile";
            return null;
        }

        // The only writes here are the evaluator ABI return tuple: pair,
        // distance, and raw-score aux. AI state and the native cache are never mutated.
        private static string TryPrefer(byte* ai, int want, int slot, byte* rec, IntPtr result,
            IntPtr pair, IntPtr distance, IntPtr aux)
        {
            if (_enemy == null) return "unavailable";
            if (slot < 0 || rec == null) return "not-cached";
            int* native = (int*)result.ToPointer();
            if (native[0] < 0 || native[1] < 0) return "native-no-pick";
            if (result != pair || distance == IntPtr.Zero || aux == IntPtr.Zero) return "invalid-output";
            float raw = *(float*)(rec + 4), adjusted = *(float*)(rec + 8), cost = *(float*)(rec + 0x34);
            if (!(raw > 0f && raw < float.PositiveInfinity && adjusted > 0f && adjusted < float.PositiveInfinity))
                return "invalid-score";
            if (*(int*)(rec + 0x38) != 1 || !(cost >= 0f && cost < 1e30f)) return "no-validated-path";
            string invalidCandidate = CacheCandidateReason(ai, want);
            if (invalidCandidate != null) return invalidCandidate;
            // Mirror the native evaluator's full return: pair, distance, and raw-score aux.
            native[0] = want;
            native[1] = slot;
            *(float*)distance.ToPointer() = cost;
            *(float*)aux.ToPointer() = raw;
            return "preferred";
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void EnsureArmed()
        {
            if (_attempted) return;
            _attempted = true;
            EnsureBasicArmed();
            try
            {
                NativeTargetGuard.EnsureTextBuffer();
                if (!Match(EvalRva, 0x48,0x8b,0xc4,0x4c,0x89,0x48,0x20,0xf3,0x0f,0x11,0x50,0x18,0x48,0x89,0x50,0x10,0x53,0x55,0x56,0x57)
                    || !Match(0x6935c9, 0xe8,0xd2,0xe8,0xff,0xff)
                    || !Match(0x6937fe, 0xe8,0x9d,0xe6,0xff,0xff)
                    || !Match(0x693bf5, 0x80,0xbf,0xa9,0x1c,0,0,0,0x74,0x14,0x45,0x8b,0xd9)
                    || !Match(0x693cba, 0x45,0x89,0x5c,0x24,0x04,0x8b,0x04,0x39,0xf3,0x0f,0x10,0x54,0x39,0x04,0xf3,0x0f,0x10,0x44,0x39,0x34,0x41,0x89,0x04,0x24)
                    || !Match(StageRva, 0x48,0x89,0x5c,0x24,0x08,0x57,0x48,0x83,0xec,0x20,0x48,0x8b,0xd9,0x0f,0x28,0xda,0x8b,0x0a,0x48,0x8b,0xfa,0x80,0xbb,0x58)
                    || !Match(0x6a89c8, 0xc6,0x83,0x58,0x22,0,0,1,0x48,0x8b,0x07,0x48,0x89,0x83,0x5c,0x22,0,0,0xf3,0x0f,0x11,0x9b,0x78,0x22,0,0))
                {
                    CombatAiLog.Log("[THNATIVE] trace unavailable: 1.5.7 byte checks failed; score test unchanged.");
                    return;
                }
                IntPtr image = NativeTargetGuard.NativeBase;
                _baseAddress = image.ToInt64();
                _evalEntry = Eval;
                _stageEntry = Stage;
                _evalHook = LocalHook.Create(image + EvalRva, _evalEntry, null);
                _stageHook = LocalHook.Create(image + StageRva, _stageEntry, null);
                _evalOriginal = (EvalFn)Marshal.GetDelegateForFunctionPointer(_evalHook.HookBypassAddress, typeof(EvalFn));
                _stageOriginal = (StageFn)Marshal.GetDelegateForFunctionPointer(_stageHook.HookBypassAddress, typeof(StageFn));
                ConfigureEvalPreference(image);
                _evalHook.ThreadACL.SetExclusiveACL(Array.Empty<int>());
                _stageHook.ThreadACL.SetExclusiveACL(Array.Empty<int>());
                _spreadTraceArmed = true;
                CombatAiLog.Log("[THNATIVE] armed eval=0x693310 stage=0x6a8910 (staging trace only)");
            }
            catch (Exception ex)
            {
                // Keep trampolines and delegates rooted even if one ACL was already enabled.
                CombatAiLog.Log($"[THNATIVE] trace setup incomplete: {ex.Message}; score test unchanged.");
            }
        }

        private static int AgentIndex(byte* ai)
        {
            byte* owner = ai == null ? null : *(byte**)ai;
            return owner == null ? -1 : *(int*)(owner + 0x10);
        }

        private static IntPtr Eval(UIntPtr ai, IntPtr pair, float range, IntPtr distance, IntPtr aux)
        {
            if (!CombatAiState.TargetHookTest || !CombatAiState.GfTargetHook)
                return _evalOriginal(ai, pair, range, distance, aux);
            byte* p = (byte*)ai.ToPointer();
            int idx = AgentIndex(p);
            if (NativeTargetScoring.SpreadJoinTest)
                return EvalJoin(ai, p, idx, pair, range, distance, aux);
            int want = NativeTargetScoring.ReadTestDemand(idx);
            if (NativeTargetScoring.SpreadTest)
                return NativeTargetScoring.SpreadEvaluatorTest && want == NativeTargetScoring.SpreadParticipant
                    ? EvalSpread(ai, p, idx, pair, range, distance, aux) : _evalOriginal(ai, pair, range, distance, aux);
            if (want < 0) return _evalOriginal(ai, pair, range, distance, aux);
            bool trace = Volatile.Read(ref EvalLines[idx]) < Budget;
            if (!trace && (!PreferEvaluatorPick || _enemy == null))
                return _evalOriginal(ai, pair, range, distance, aux);

            EvalScope prior = _scope;
            _scope = new EvalScope { Ai = ai, Want = want, Id = trace ? Interlocked.Increment(ref _sequence) : 0 };
            IntPtr result;
            EvalScope done;
            try { result = _evalOriginal(ai, pair, range, distance, aux); }
            finally { done = _scope; _scope = prior; }
            try
            {
                if (result == IntPtr.Zero || !CombatAiState.TargetHookTest || !CombatAiState.GfTargetHook
                    || NativeTargetScoring.ReadTestDemand(idx) != want) return result;
                int* pick = (int*)result.ToPointer();
                int nativePick = pick[0], nativeSlot = pick[1];
                byte* wantRec = null;
                int count = *(int*)(p + 0x1be4);
                int wantSlot = -1, wantState = -1, pickState = -1;
                float wantScore = float.NaN, wantCost = float.NaN, pickScore = float.NaN, pickCost = float.NaN;
                if (count >= 0 && count <= 16)
                {
                    for (int slot = 0; slot < count; slot++)
                    {
                        byte* rec = p + 0x1824 + 0x3c * slot;
                        if (slot == pick[1])
                        {
                            pickScore = *(float*)(rec + 8); pickCost = *(float*)(rec + 0x34); pickState = *(int*)(rec + 0x38);
                        }
                        if (*(int*)rec == want)
                        {
                            wantRec = rec;
                            wantSlot = slot; wantScore = *(float*)(rec + 8); wantCost = *(float*)(rec + 0x34); wantState = *(int*)(rec + 0x38);
                        }
                    }
                }
                string preference = !PreferEvaluatorPick ? "score-only" : nativePick == want ? "already-picked" :
                    TryPrefer(p, want, wantSlot, wantRec, result, pair, distance, aux);
                if (!trace || Interlocked.Increment(ref EvalLines[idx]) > Budget) return result;
                if (preference == "preferred")
                {
                    pickScore = wantScore;
                    pickCost = wantCost;
                    pickState = wantState;
                }
                CombatAiLog.Log($"[THEVAL] id={done.Id} agent=#{idx} want=#{want} pick=#{pick[0]} slot={pick[1]} n={count} nearestFlag={p[0x1ca9]} " +
                    $"wantSlot={wantSlot} wantScore={wantScore:G9} wantCost={wantCost:G9} wantState={wantState} " +
                    $"pickScore={pickScore:G9} pickCost={pickCost:G9} pickState={pickState} scoreHits={done.ScoreHits} scoreReturn={done.LastReturn:G9}" +
                    $" nativePick=#{nativePick} nativeSlot={nativeSlot} preference={preference}");
            }
            catch (Exception) { } // On observation failure, preserve the available native result.
            return result;
        }

        private static string Source(long caller) => caller switch
        {
            0x697ee9 or 0x698086 or 0x6980b8 or 0x698108 or 0x698121 or 0x698149 or 0x698181 => "mode",
            0x6a2183 => "ranged",
            0x6a2a31 => "defend",
            0x6a74cd => "mailbox",
            0x5d6699 => "reset",
            _ => "unknown"
        };

        private static void Stage(UIntPtr ai, IntPtr pair, float value)
        {
            if (!CombatAiState.TargetHookTest || !CombatAiState.GfTargetHook)
            {
                _stageOriginal(ai, pair, value);
                return;
            }
            if (NativeTargetScoring.SpreadJoinTest)
            {
                _stageOriginal(ai, pair, value);
                return;
            }
            byte* p = (byte*)ai.ToPointer();
            int idx = AgentIndex(p);
            int want = NativeTargetScoring.ReadTestDemand(idx);
            bool spread = NativeTargetScoring.SpreadEvaluatorTest && want == NativeTargetScoring.SpreadParticipant;
            if ((!spread && (want < 0 || NativeTargetScoring.SpreadTest)) || pair == IntPtr.Zero || Volatile.Read(ref StageLines[idx]) >= Budget)
            {
                _stageOriginal(ai, pair, value);
                return;
            }
            int* request = (int*)pair.ToPointer();
            int pick = request[0], slot = request[1];
            int previous = *(int*)(p + (p[0x2258] != 0 ? 0x225c : 0x1504));
            long caller = -1;
            if (pick != previous)
            {
                try
                {
                    IntPtr ret = HookRuntimeInfo.ReturnAddress;
                    if (ret != IntPtr.Zero) caller = ret.ToInt64() - _baseAddress;
                }
                catch (Exception) { } // Still call native if caller lookup fails.
            }
            _stageOriginal(ai, pair, value);
            if (pick == previous || NativeTargetScoring.ReadTestDemand(idx) != want
                || Interlocked.Increment(ref StageLines[idx]) > Budget) return;
            try
            {
                long id = Interlocked.Increment(ref _sequence);
                CombatAiLog.Log($"[{(spread ? "THSPREADSTAGE" : "THSTAGE")}] id={id} agent=#{idx} want=#{want} prior=#{previous} pick=#{pick} slot={slot} " +
                    $"pending=#{*(int*)(p + 0x225c)} pendingSlot={*(int*)(p + 0x2260)} bank=#{*(int*)(p + 0x1504)} source={Source(caller)} ret=0x{caller:x}");
            }
            catch (Exception) { }
        }
    }
}
