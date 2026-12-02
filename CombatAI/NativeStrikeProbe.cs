using System;
using TaleWorlds.MountAndBlade;

namespace CombatAI
{
    // =====================================================================
    // NATIVE STRIKE PROBE — read-only access to native's own combat-range
    // evaluation, maintained per-agent inside the melee behavior tick.
    //
    // Decode basis (retail 1.4.5 eval_strike_windows @0x6b9260 +
    // defend_standoff @0x6b02f0, Ghidra decompiles; 1.5.7 counterparts
    // byte-verified). CRITICAL LAYOUT FACT: eval_strike_windows receives
    // the lazy-cache struct at aiComp+0x8 -- defend_standoff calls it as
    // eval_strike_windows(param_1 + 1) with param_1 = aiComp (proven by
    // its direct use of aiComp+0x2114/+0x1804) and then reads the byte
    // at aiComp+0xe6 as its attack gate. The cache-relative strike bytes
    // at cache+0xdc..0xdf therefore live at OWNER-BASE aiComp+0xe4..0xe7
    // (the session-6c "+0xdc" note was cache-relative -- off by 8):
    //   aiComp+0xe4  byte  can-strike: composite strike-window verdict
    //                      (dist within budget + side/geometry conditions)
    //   aiComp+0xe5  byte  in-reach: (xyDist - facingDot*strikeDist)
    //                      - margin <= 0 -- THE combat-range check
    //   aiComp+0xe6  byte  attack-action available (anim rec check);
    //                      defend_standoff gates on exactly this byte
    //   aiComp+0xe7  byte  threat window byte
    //   aiComp+0xa8  float attack range (lazy_field_a8 writes init
    //                      10000.0f = 0x461c4000 at cache+0xa0)
    //   aiComp+0xec  float effective strike distance as used inside the
    //                      in-reach formula (cache+0xe4, lazy_field_e4)
    //   aiComp+0x10  dword lazy-validity bits; bit 0x80 = strike bytes
    //                      fresh this evaluation cycle
    //
    // IMPORTANT SEMANTICS: the lazy evaluator computes these against the
    // agent's COMMITTED native target, refreshed while the melee behavior
    // runs. In hook mode the group pair IS the native commit (baseline), so
    // the bytes describe exactly the fight the FSM is deciding on. With no
    // committed target they are stale — callers only read them with a pair.
    //
    // READ-ONLY, fail-closed: any null/garbage pointer chain -> false.
    // =====================================================================
    internal static class NativeStrikeProbe
    {
        private const int AgentOffAiComp     = 0x888;
        private const int AiCompOffCanStrike = 0xe4;
        private const int AiCompOffInReach   = 0xe5;
        private const int AiCompOffInAtkAct  = 0xe6;
        private const int AiCompOffThreat    = 0xe7;
        private const int AiCompOffAtkRange  = 0xa8;
        private const int AiCompOffStrikeDst = 0xec;
        private const int AiCompOffValidBits = 0x10;
        private const uint ValidStrikeWindows = 0x80;

        internal struct StrikeRead
        {
            public int CanStrike;
            public int InReach;
            public int InAtkAct;
            public int Threat;
            public float AtkRange;
            public float StrikeDist;
            public bool Fresh;
            public bool Valid;
        }

        internal static unsafe StrikeRead Read(Agent a)
        {
            StrikeRead r = default(StrikeRead);
            try
            {
                if (a == null)
                    return r;
                UIntPtr agentPtr = NativeTargetGuard.GetAgentPtr(a);
                if (agentPtr == UIntPtr.Zero)
                    return r;
                byte* aiComp = *(byte**)(agentPtr + AgentOffAiComp).ToPointer();
                if (aiComp == null)
                    return r;
                r.CanStrike = *(byte*)(aiComp + AiCompOffCanStrike);
                r.InReach   = *(byte*)(aiComp + AiCompOffInReach);
                r.InAtkAct  = *(byte*)(aiComp + AiCompOffInAtkAct);
                r.Threat    = *(byte*)(aiComp + AiCompOffThreat);
                r.AtkRange  = *(float*)(aiComp + AiCompOffAtkRange);
                r.StrikeDist = *(float*)(aiComp + AiCompOffStrikeDst);
                r.Fresh     = (*(uint*)(aiComp + AiCompOffValidBits) & ValidStrikeWindows) != 0;
                r.Valid = true;
            }
            catch { }
            return r;
        }

        // Native's own verdict: the committed target is strikable right now.
        // Both gates must pass -- can-strike is the window check, in-reach
        // the distance-along-facing check (eval_strike_windows writes them
        // as a pair; either alone fires on edge geometry).
        internal static bool TargetStrikable(Agent a)
        {
            StrikeRead r = Read(a);
            // Fresh is mandatory: ai79 proved non-fresh reads return
            // garbage-nonzero (cs=146/ir=121 on a stale struct), which
            // would otherwise pass the !=0 tests as a false strikable.
            return r.Valid && r.Fresh && r.CanStrike != 0 && r.InReach != 0;
        }

        // Pair-id match probe (session 6g): compute_basic_score doubles the
        // score and adds +65/+7.5 when the candidate's agent-record +0x4fc
        // equals the scorer's aiComp+0x2094 -- the assigned-opponent system.
        // If arena fighters carry matched ids, that term dominates all
        // relational scoring. Read-only, fail-closed (-2 = unreadable).
        private const int AgentOffPairId  = 0x4fc;
        private const int AiCompOffPairId = 0x2094;

        internal static unsafe bool ReadPairIds(Agent self, Agent cand, out int ownId, out int candId)
        {
            ownId = -2; candId = -2;
            try
            {
                if (self == null || cand == null)
                    return false;
                UIntPtr selfPtr = NativeTargetGuard.GetAgentPtr(self);
                UIntPtr candPtr = NativeTargetGuard.GetAgentPtr(cand);
                if (selfPtr == UIntPtr.Zero || candPtr == UIntPtr.Zero)
                    return false;
                byte* selfAi = *(byte**)(selfPtr + AgentOffAiComp).ToPointer();
                if (selfAi == null)
                    return false;
                ownId = *(int*)(selfAi + AiCompOffPairId);
                candId = *(int*)(candPtr + AgentOffPairId);
                return true;
            }
            catch { }
            return false;
        }
    }
}
