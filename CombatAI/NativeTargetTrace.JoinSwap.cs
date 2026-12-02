using System.Collections.Generic;
using System.Diagnostics;

namespace CombatAI
{
    internal static unsafe partial class NativeTargetTrace
    {
        private struct JoinSwapTicket
        {
            public int Generation, Peer, From, To;
            public long Until;
            public bool Cooldown;
        }

        private static readonly Dictionary<int, JoinSwapTicket> _joinSwapTickets = new Dictionary<int, JoinSwapTicket>();
        private static int _joinSwapLogCount;

        private static bool JoinSwapReady(JoinSnapshot snapshot, int idx)
            => snapshot.SwapReady != null && idx >= 0 && idx < snapshot.SwapReady.Length && snapshot.SwapReady[idx];

        private static float JoinSwapDistanceSquared(byte* a, byte* b)
        {
            if (a == null || b == null) return float.NaN;
            byte* aMotion = *(byte**)(a + 0x20);
            byte* bMotion = *(byte**)(b + 0x20);
            if (aMotion == null || bMotion == null) return float.NaN;
            float dx = *(float*)(bMotion + 0xc) - *(float*)(aMotion + 0xc);
            float dy = *(float*)(bMotion + 0x10) - *(float*)(aMotion + 0x10);
            return dx * dx + dy * dy;
        }

        private static bool JoinSwapBetter(byte* actor, byte* old, byte* next)
            => TryJoinDistance(actor, next, out float newD2)
                && JoinSwapPolicy.BetterMatch(JoinSwapDistanceSquared(actor, old), newD2);

        private static bool TryAllowJoinSwapLocked(byte* p, byte* self, byte* mission, JoinSnapshot snapshot,
            int team, int actor, int peer, int from, int to, int nativeSlot, out JoinSwapTicket allowed)
        {
            allowed = default;
            if (p == null || self == null || mission == null || snapshot == null
                || peer < 0 || actor == peer || from < 0 || from == to
                || !JoinActorValid(p, actor, snapshot)
                || !JoinSwapReady(snapshot, actor) || !JoinSwapReady(snapshot, peer)
                || JoinEffectiveTarget(p) != from || JoinHandoff(p)) return false;

            int recordSpan = *(int*)(mission + 0x62da44);
            byte* peerRecord = NativeTargetScoring.ActiveRecord(mission, recordSpan, peer);
            byte* fromRecord = NativeTargetScoring.ActiveRecord(mission, recordSpan, from);
            byte* toRecord = NativeTargetScoring.ActiveRecord(mission, recordSpan, to);
            if (peerRecord == null || fromRecord == null || toRecord == null
                || *(int*)(peerRecord + 0xb60) != team
                || *(int*)(fromRecord + 0xb60) == team
                || *(int*)(toRecord + 0xb60) == team) return false;

            byte* peerAi = *(byte**)(peerRecord + 0x888);
            if (peerAi == null || !JoinActorValid(peerAi, peer, snapshot)
                || JoinEffectiveTarget(peerAi) != to || JoinHandoff(peerAi)) return false;

            byte* rec = p + 0x1824 + nativeSlot * 0x3c;
            float raw = *(float*)(rec + 4), adjusted = *(float*)(rec + 8), cost = *(float*)(rec + 0x34);
            if (*(int*)rec != to || *(int*)(rec + 0x38) != 1 || !(cost >= 0f && cost < 1e30f)
                || !(raw > 0f && raw < float.PositiveInfinity && adjusted > 0f && adjusted < float.PositiveInfinity)) return false;

            if (CountJoinClaimsLocked(mission, snapshot, team, from, actor,
                    snapshot.Generation, false, out _, out _) != 0
                || !JoinSwapBetter(self, fromRecord, toRecord)
                || !JoinSwapBetter(peerRecord, toRecord, fromRecord)) return false;

            long now = Stopwatch.GetTimestamp();
            bool mineActive = _joinSwapTickets.TryGetValue(actor, out JoinSwapTicket mine)
                && mine.Generation == snapshot.Generation && mine.Until > now;
            bool peerActive = _joinSwapTickets.TryGetValue(peer, out JoinSwapTicket peerTicket)
                && peerTicket.Generation == snapshot.Generation && peerTicket.Until > now;
            if ((mineActive && mine.Cooldown) || (peerActive && peerTicket.Cooldown)) return false;

            if (peerActive && JoinSwapPolicy.IsReciprocal(actor, peer, from, to,
                    peerTicket.Peer, peerTicket.From, peerTicket.To))
            {
                long cooldownUntil = now + Stopwatch.Frequency * 2L;
                JoinSwapTicket actorCooldown = new JoinSwapTicket
                {
                    Generation = snapshot.Generation,
                    Peer = peer,
                    From = from,
                    To = to,
                    Until = cooldownUntil,
                    Cooldown = true
                };
                peerTicket.Generation = snapshot.Generation;
                peerTicket.Until = cooldownUntil;
                peerTicket.Cooldown = true;
                _joinSwapTickets[actor] = actorCooldown;
                _joinSwapTickets[peer] = peerTicket;
                allowed = actorCooldown;
                return true;
            }

            bool identicalLiveOffer = mineActive && !mine.Cooldown
                && mine.Peer == peer && mine.From == from && mine.To == to;
            if (!identicalLiveOffer)
            {
                _joinSwapTickets[actor] = new JoinSwapTicket
                {
                    Generation = snapshot.Generation,
                    Peer = peer,
                    From = from,
                    To = to,
                    Until = now + Stopwatch.Frequency * 3L / 4L,
                    Cooldown = false
                };
            }
            return false;
        }
    }
}
