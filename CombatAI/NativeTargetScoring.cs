using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using EasyHook;
using TaleWorlds.MountAndBlade;

namespace CombatAI
{
    // =====================================================================
    // NATIVE TARGET SCORING (combatai.targethook) — score-side weighting of
    // the REAL native melee target formula.
    //
    // Instead of asserting targets managed-side (SetTargetAgent stomps the
    // native pending-commit path), this detours apply_crowd_adjustment --
    // the LAST function to touch every melee candidate's score. Retail
    // 1.4.5 FUN_18069ff20 = 1.5.7 rva 0x691ea0 (verified bytes: xmm2 =
    // baseScore param, [rcx+0x15a4]/[rcx+0x15a0] gates, in_range_gate,
    // then call -> scrum_rank at 0x693d70). Called from exactly 3 sites,
    // all inside the melee target pipeline:
    //   1. build_enemy_cache_melee (fill, once per candidate),
    //   2. eval_enemy_cache_melee re-score x2 (stale recs >0.8s or moved).
    // Signature: float fn(longlong* aiComp, longlong* candAgent, float
    // baseScore) -> returns the crowd/scrum-adjusted score. The detour
    // multiplies the REAL score by our factor -- native cache insert,
    // sorted order, argmax, switch hysteresis, commit path all untouched.
    //
    // FSM DEMAND (2v1 layer): managed pokes _fsmDemand[agentIdx]=candIdx;
    // the detour returns a dominant score so the demanded candidate wins
    // the native argmax through the native commit path (no SetTargetAgent).
    // Only applies when the native score is positive (a rejected <=0 score
    // stays rejected -- the demand can never resurrect an invalid target).
    //
    // WEIGHTS (phase 2): factors computed inside the detour from native
    // pointers (candidate's aiComp = *(cand+0x888) -> +0x144 attacker queue,
    // +0x1504 its target; self = *(aiComp)+0x10). Weight table is currently
    // pass-through (x1.0) while the hook is validated.
    //
    // FAIL CLOSED everywhere: no verified address -> no hook -> group fight
    // falls back to the managed EnsureTargetAgent assert path.
    //   combatai.targethook on     - arm the hook now
    //   combatai.targethook off    - dispose + clear demands
    //   combatai.targethook scan   - locate + report only
    //   combatai.targethook status - full state line
    // =====================================================================
    public static partial class NativeTargetScoring
    {
        // ---- verified offsets ----
        private const int AgentOffIndex    = 0x10;   // agent record: own index
        private const int AgentOffAiComp   = 0x888;  // agent -> aiComp
        private const int AiCompOffQueue   = 0x144;  // attackers-on-me queue[4]{idx,score}
        private const int AiCompOffTarget  = 0x1504; // its committed target idx
        private const int MaxAgents        = 2048;

        // FSM demand factor: multiplies a positive native score so the
        // demanded candidate dominates the argmax + the 1.5x switch margin.
        private const float FsmDemandMul = 1000f;

        public static bool Armed { get; private set; }
        private static bool _scanned;
        private static IntPtr _addrScore;
        private static bool _sigFallback;

        // hook + original-call delegate (kept alive for the session; IList
        // keeps EasyHook types out of member signatures -- same pattern as
        // NativeTargetGuard / NativeSteerOverride).
        private static IList _hooks;
        private static NativeScoreDelegate _callScore;
        private static NativeScoreDelegate _detourScore;

        [UnmanagedFunctionPointer(CallingConvention.ThisCall, SetLastError = true)]
        private delegate float NativeScoreDelegate(UIntPtr aiComp, UIntPtr candAgent, float baseScore);

        // ---- FSM demand table ---------------------------------------------
        // _fsmDemand[agentIdx] = candidate agent idx the FSM wants native to
        // lock, or -1. Written on the main thread (DrivePerFrameCore), read
        // inside the detour on AI-tick threads -- aligned int reads are
        // atomic; a torn demand at worst picks the wrong candidate one tick.
        private static readonly int[] _fsmDemand = new int[MaxAgents];
        private static int[] _testDemand = new int[MaxAgents];
        private static int[] _testScoreLines = new int[MaxAgents];
        private static int _demandCount;

        internal static void SetTestDemand(int idx, int want)
        {
            if (idx < 0 || idx >= MaxAgents || Volatile.Read(ref _testDemand[idx]) == want) return;
            Interlocked.Exchange(ref _testScoreLines[idx], 0);
            NativeTargetTrace.ResetBudget(idx);
            Volatile.Write(ref _testDemand[idx], want);
        }

        internal static int ReadTestDemand(int idx) => idx >= 0 && idx < MaxAgents
            ? Volatile.Read(ref _testDemand[idx]) : -1;

        // ---- bounded [NTSCORE] logging ----
        // First-score lines get their OWN budget: demand lines used to share
        // it and starved first-score visibility (ai75: 155 demand lines ate
        // the whole 160-line budget in 0.36s -> 5 first-score lines total).
        private static int _nsLines;
        private const int MaxNsLines = 160;
        private static int _nsDemandLines;
        private const int MaxNsDemandLines = 60;
        private static long _hits, _forced;
        private static int _seenCount;
        // bool[] not HashSet: the detour runs on parallel AI-tick workers and
        // HashSet.Add can corrupt/hang under concurrent writers.
        private static readonly int[] _seenAgents = new int[MaxAgents];

        private static void NsLog(string msg) { if (!NativeTargetGuard.Quiet) CombatAiLog.Log(msg); }

        static NativeTargetScoring()
        {
            ClearDemandAll();
        }

        // ------------------------------------------------------------------
        // FSM demand API (main thread only). SetFsmDemand(idx, cand) makes
        // cand dominate agent idx's next scoring pass; -1/none -> Clear.
        // ------------------------------------------------------------------
        public static void SetFsmDemand(int agentIdx, int candIdx)
        {
            if (agentIdx < 0 || agentIdx >= MaxAgents) return;
            try
            {
                if (_fsmDemand[agentIdx] == candIdx) return;
                bool wasNone = _fsmDemand[agentIdx] < 0;
                _fsmDemand[agentIdx] = candIdx;
                if (wasNone && candIdx >= 0) _demandCount++;
                if (!wasNone && candIdx < 0) _demandCount--;
                if (candIdx >= 0 && _nsDemandLines < MaxNsDemandLines)
                {
                    _nsDemandLines++;
                    NsLog($"[NTSCORE] fsm-demand agent#{agentIdx} -> cand#{candIdx}");
                }
            }
            catch { }
        }

        public static void ClearFsmDemand(int agentIdx)
        {
            if (agentIdx < 0 || agentIdx >= MaxAgents) return;
            if (_fsmDemand[agentIdx] >= 0) _demandCount--;
            _fsmDemand[agentIdx] = -1;
        }

        public static void ClearDemandAll()
        {
            for (int i = 0; i < MaxAgents; i++)
            {
                _fsmDemand[i] = -1;
                SetTestDemand(i, -1);
            }
            _demandCount = 0;
        }

        // ------------------------------------------------------------------
        // Scan: resolve apply_crowd_adjustment.
        //   Primary: byte-verify at the decoded 1.5.7 rva 0x691ea0.
        //   Fallback: full .text signature scan.
        // Prologue (verified on the installed 1.5.7 dll):
        //   mov [rsp+8],rbx ; push rdi ; sub rsp,0x30 ; movaps [rsp+0x20],xmm6
        //   xorps xmm0,xmm0 ; movaps xmm6,xmm2 ; mov rdi,rdx ; comiss xmm6,xmm0
        //   mov rbx,rcx ; jbe rel32 ; cmp dword [rcx+0x15a4],0 ; jl ...
        //   cmp byte [rcx+0x15a0],0 ; je ...
        // ------------------------------------------------------------------
        private const string ScoreSig =
            "48 89 5c 24 08 57 48 83 ec 30 0f 29 74 24 20 0f 57 c0 0f 28 f2 " +
            "48 8b fa 0f 2f f0 48 8b d9 0f 86 ?? ?? ?? ?? 83 b9 a4 15 00 00";

        private const int ScoreRvaHint = 0x691ea0;   // 1.5.7

        private static unsafe bool LooksLikeScoreFn(IntPtr addr)
        {
            byte* p = (byte*)addr;
            // prologue prefix
            byte[] head = { 0x48, 0x89, 0x5C, 0x24, 0x08, 0x57, 0x48, 0x83, 0xEC, 0x30,
                            0x0F, 0x29, 0x74, 0x24, 0x20, 0x0F, 0x57, 0xC0, 0x0F, 0x28,
                            0xF2, 0x48, 0x8B, 0xFA, 0x0F, 0x2F, 0xF0, 0x48, 0x8B, 0xD9 };
            for (int i = 0; i < head.Length; i++)
                if (p[i] != head[i]) return false;
            // within the next 0x70 bytes: both gate cmps + a call (scrum_rank)
            bool has15a4 = false, has15a0 = false, hasCall = false;
            for (int i = 0x20; i < 0x90; i++)
            {
                if (p[i] == 0x83 && p[i + 1] == 0xB9 && p[i + 2] == 0xA4 && p[i + 3] == 0x15) has15a4 = true;
                if (p[i] == 0x80 && p[i + 1] == 0xB9 && p[i + 2] == 0xA0 && p[i + 3] == 0x15) has15a0 = true;
                if (p[i] == 0xE8) hasCall = true;
            }
            return has15a4 && has15a0 && hasCall;
        }

        private static string Scan()
        {
            if (!NativeTargetGuard.EnsureInitialized())
                return "targethook: native init failed — see [NH] log.";
            try
            {
                _scanned = true;
                _sigFallback = false;
                NativeTargetGuard.EnsureTextBuffer();
                byte[] buf = NativeTargetGuard.TextBuffer;
                if (buf == null || buf.Length < 0x100)
                {
                    NsLog("[NTSCORE] ERROR: .text buffer unavailable.");
                    return StatusLine();
                }
                // RVA hint first: byte-verify the decoded 1.5.7 address.
                IntPtr hint = NativeTargetGuard.NativeBase + ScoreRvaHint;
                if (LooksLikeScoreFn(hint))
                {
                    _addrScore = hint;
                    NsLog($"[NTSCORE] score fn verified @0x{_addrScore.ToInt64():x} (rva 0x{ScoreRvaHint:x})");
                }
                else
                {
                    NsLog("[NTSCORE] rva hint failed — signature scan.");
                    _addrScore = IntPtr.Zero;
                    for (int i = 0; i + 0x100 <= buf.Length; i++)
                    {
                        IntPtr cand = NativeTargetGuard.NativeBase + NativeTargetGuard.TextRva + i;
                        if (LooksLikeScoreFn(cand))
                        {
                            _addrScore = cand;
                            _sigFallback = true;
                            NsLog($"[NTSCORE] score fn signature hit @0x{cand.ToInt64():x} " +
                                  $"(rva 0x{(NativeTargetGuard.TextRva + i):x})");
                            break;
                        }
                    }
                }
                if (_addrScore == IntPtr.Zero)
                    NsLog("[NTSCORE] apply_crowd_adjustment NOT FOUND — native scoring unavailable (fail closed).");
                return StatusLine();
            }
            catch (Exception ex)
            {
                NsLog("[NTSCORE] ERROR in Scan: " + ex);
                return "targethook: scan failed — see [NTSCORE] log.";
            }
        }

        // ------------------------------------------------------------------
        // Arm/disarm. NoInlining isolates the EasyHook/JIT surface.
        // ------------------------------------------------------------------
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string Arm()
        {
            try
            {
                if (!_scanned)
                {
                    string r = Scan();
                    if (!_scanned) return r;
                }
                if (_addrScore == IntPtr.Zero)
                    return "targethook: score fn unresolved — cannot arm (fail closed). " + StatusLine();
                if (_callScore != null)
                    return "targethook: already armed. " + StatusLine();
                _hooks = _hooks ?? new List<LocalHook>();
                try
                {
                    _detourScore = new NativeScoreDelegate(DetourScore);
                    // Recipe (NativeTargetGuard/NSTEER): capture the ORIGINAL
                    // delegate BEFORE LocalHook.Create patches the prologue.
                    _callScore = (NativeScoreDelegate)Marshal.GetDelegateForFunctionPointer(
                        _addrScore, typeof(NativeScoreDelegate));
                    LocalHook h = LocalHook.Create(_addrScore, _detourScore, null);
                    h.ThreadACL.SetExclusiveACL(new int[0]);
                    _hooks.Add(h);
                    Armed = true;
                    NsLog($"[NTSCORE] armed: score detour @0x{_addrScore.ToInt64():x} " +
                          $"(rva 0x{(_addrScore.ToInt64() - NativeTargetGuard.NativeBase.ToInt64()):x}{(_sigFallback ? ", sig-scan" : "")})");
                }
                catch (Exception ex)
                {
                    _callScore = null;
                    _detourScore = null;
                    NsLog($"[NTSCORE] hook create failed @0x{_addrScore.ToInt64():x}: {ex}");
                    return "targethook: hook create FAILED — see [NTSCORE]. " + StatusLine();
                }
                return "targethook: armed. " + StatusLine();
            }
            catch (Exception ex)
            {
                NsLog("[NTSCORE] ERROR in Arm: " + ex);
                return "targethook: arm failed — see [NTSCORE] log. " + StatusLine();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string Disarm()
        {
            try
            {
                ClearDemandAll();
                if (_hooks != null)
                {
                    foreach (object h in _hooks)
                    {
                        try { ((IDisposable)h).Dispose(); } catch { }
                    }
                    _hooks.Clear();
                }
                _hooks = null;
                _callScore = null;
                _detourScore = null;
                Armed = false;
                _autoArmSuppressed = true;
                NsLog("[NTSCORE] disarmed — hook disposed, demands cleared.");
                return "targethook: OFF (hook disposed, demands cleared).";
            }
            catch (Exception ex)
            {
                NsLog("[NTSCORE] ERROR in Disarm: " + ex);
                return "targethook: disarm failed — see [NTSCORE] log.";
            }
        }

        public static void Shutdown()
        {
            if (Armed || (_hooks != null && _hooks.Count > 0))
                Disarm();
        }

        // Auto-arm for group native targeting: idempotent — scans + hooks on
        // the first hookWanted tick. FAIL CLOSED: false leaves group fight on
        // the managed EnsureTargetAgent assert path.
        private static bool _autoArmFailed;
        private static bool _autoArmSuppressed;
        public static bool EnsureArmed()
        {
            try
            {
                if (Armed)
                    return true;
                if (_autoArmFailed || _autoArmSuppressed)
                    return false;
                Arm();
                if (Armed)
                    return true;
                _autoArmFailed = true;
                NsLog("[NTSCORE] EnsureArmed: could not arm — group uses managed target asserts.");
                return false;
            }
            catch (Exception ex)
            {
                _autoArmFailed = true;
                NsLog("[NTSCORE] ERROR in EnsureArmed (group stays managed): " + ex);
                return false;
            }
        }

        private static string StatusLine()
        {
            long rva = _addrScore != IntPtr.Zero && NativeTargetGuard.NativeBase != IntPtr.Zero
                ? _addrScore.ToInt64() - NativeTargetGuard.NativeBase.ToInt64() : -1;
            return $"targethook: flag={(CombatAiState.GfTargetHook ? "on" : "off")} armed={Armed} scanned={_scanned} " +
                   $"scoreFn=0x{_addrScore.ToInt64():x} (rva 0x{rva:x}{(_sigFallback ? " sigscan" : "")}) " +
                   $"hits={_hits} forced={_forced} demands={_demandCount} agents={_seenCount} " +
                   $"logLines={_nsLines}/{MaxNsLines} demandLog={_nsDemandLines}/{MaxNsDemandLines}";
        }

        public static string HandleConsole(List<string> args)
        {
            try
            {
                string a = args.Count > 0 ? args[0].Trim().ToLowerInvariant() : "status";
                switch (a)
                {
                    case "on":
                        CombatAiState.GfTargetHook = true;
                        _autoArmSuppressed = false;
                        _autoArmFailed = false;
                        return "targethook: ON. " + EnsureArmed() + " " + StatusLine();
                    case "off":
                        CombatAiState.GfTargetHook = false;
                        return Disarm();
                    case "scan":
                        return Scan();
                    case "status":
                        return StatusLine();
                    default:
                        return "Usage: combatai.targethook [on|off|scan|status]  " +
                               "(group fight: native picks targets via the REAL score " +
                               "formula + our FSM-demand factor inside the detour; " +
                               "off = managed EnsureTargetAgent asserts)";
                }
            }
            catch (Exception ex)
            {
                NsLog("[NTSCORE] ERROR handling targethook command (EasyHook load failure?): " + ex);
                return "targethook: failed — see [NTSCORE] log. " + StatusLine();
            }
        }

        // ------------------------------------------------------------------
        // Detour — float apply_crowd_adjustment(longlong* aiComp,
        //                                       longlong* candAgent,
        //                                       float baseScore).
        // Runs on AI-tick threads (possibly parallel workers): pure pointer
        // math + fixed-array reads, zero allocation, never throws.
        //
        // selfIdx = *(int*)(*(ulong*)aiComp + 0x10)   (owner Agent +0x10)
        // candIdx = *(int*)(candAgent + 0x10)
        //
        // weight = 1.0 pass-through unless the FSM-demand table names this
        // (self,cand) pair -> dominant multiplier so native's own argmax +
        // commit picks it through the NATIVE path (no SetTargetAgent).
        // ------------------------------------------------------------------
        private unsafe static float DetourScore(UIntPtr aiComp, UIntPtr candAgent, float baseScore)
        {
            NativeScoreDelegate orig = _callScore;
            if (orig == null)
                return baseScore;
            float s;
            try { s = orig(aiComp, candAgent, baseScore); }
            catch { return baseScore; }
            try
            {
                byte* self = *(byte**)aiComp.ToPointer();      // owner Agent
                if (self == null || candAgent == UIntPtr.Zero)
                    return s;
                int selfIdx = *(int*)(self + AgentOffIndex);
                int candIdx = *(int*)((byte*)candAgent.ToPointer() + AgentOffIndex);
                if (selfIdx < 0 || selfIdx >= MaxAgents || candIdx < 0 || candIdx >= MaxAgents)
                    return s;
                _hits++;
                if (_seenAgents[selfIdx] == 0)
                {
                    _seenAgents[selfIdx] = 1;
                    _seenCount++;
                    if (_nsLines < MaxNsLines)
                    {
                        _nsLines++;
                        NsLog($"[NTSCORE] first score agent#{selfIdx} cand#{candIdx} base={baseScore:F2} adj={s:F2}");
                    }
                }
                if (SpreadJoinCacheTest && NativeTargetTrace.TryJoinCacheScore(aiComp, candIdx, baseScore, s, out float key))
                    return key;
                if (CombatAiState.TargetHookTest && CombatAiState.GfTargetHook)
                {
                    int test = Volatile.Read(ref _testDemand[selfIdx]);
                    SpreadMode mode = CurrentSpreadMode;
                    if (mode != SpreadMode.Off)
                        return mode == SpreadMode.Score && test == SpreadParticipant ? SpreadScore((byte*)aiComp.ToPointer(), self,
                            (byte*)candAgent.ToPointer(), selfIdx, candIdx, s) : s;
                    if (test >= 0)
                    {
                        if (candIdx != test) return s;
                        float output = s > 0f ? (baseScore > 0f ? baseScore : s) * FsmDemandMul : s;
                        if (s > 0f) _forced++;
                        long eval = NativeTargetTrace.RecordScore(aiComp, test, output);
                        if (Volatile.Read(ref _testScoreLines[selfIdx]) < 8
                            && Interlocked.Increment(ref _testScoreLines[selfIdx]) <= 8)
                            NsLog($"[THSCORE] agent=#{selfIdx} want=#{test} base={baseScore:G9} adj={s:G9} returned={output:G9} boosted={(s > 0f ? 1 : 0)} eval={eval}");
                        return output;
                    }
                }
                if (CombatAiState.ManagedChargeTargets) return s;
                int want = _fsmDemand[selfIdx];
                if (want >= 0 && want == candIdx && s > 0f)
                {
                    _forced++;
                    return s * FsmDemandMul;
                }
            }
            catch { }
            return s;
        }
    }
}
