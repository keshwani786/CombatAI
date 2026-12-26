using System;
using System.Numerics;
using Commit = CombatAI.ManagedSuggestCommit;
using Tactics = CombatAI.ManagedGroupTactics;

namespace BattleBoard
{
    // A timing adapter, not a damage or animation simulation. Each phase reads
    // the same releases before changing any target or writing movement.
    internal static class Exchange
    {
        internal enum Stage { Approach, Ready, Hold, Feint, Aim, Release, Recover, Block }

        internal struct State
        {
            public Stage Phase;
            public int AttackTarget, GuardAgainst, LastBiteAttacker, LastBiteAttempt;
            public float Until, NextAttackAt, ReleaseAt, LastReleaseEnd, ReadySince, LastSwingAt, LastBlockAt;
            public int Attempts, Releases, Blocks;
            public bool PendingOutcome, WillFeint;
            public bool IsReady => Phase == Stage.Ready || Phase == Stage.Hold || Phase == Stage.Feint || Phase == Stage.Aim;
            public bool IsAttacking => IsReady || Phase == Stage.Release;
            public bool PlantsFeet => Phase == Stage.Aim || Phase == Stage.Release;
        }

        public static void Tick(World w)
        {
            foreach (Fighter f in w.Agents)
            {
                if (!f.Alive) continue;
                ref State state = ref f.Combat;
                if (f.IsPlayer) { state.Phase = Stage.Approach; continue; }
                Fighter target = w.ById(state.AttackTarget);
                if (state.IsReady && (f.Id == w.PinnedId || f.Committed != state.AttackTarget
                    || w.Now - state.ReadySince > Tactics.GroupReadyLimit
                    || !SafeWindow(w, f, target, Fighter.Reach * 1.05f, false, state.Phase == Stage.Aim)))
                    Recover(f, w.Now);
                if (w.Now < state.Until && state.Phase != Stage.Aim) continue;
                switch (state.Phase)
                {
                    case Stage.Ready:
                        state.Phase = Stage.Hold;
                        state.Until = state.ReleaseAt;
                        break;
                    case Stage.Hold:
                        if (state.WillFeint)
                        {
                            state.WillFeint = false;
                            state.Phase = Stage.Feint;
                            state.Until = w.Now + 0.24f;
                            SimLog.Write($"[FEINT] t={w.Now:F2} #{f.Id} target=#{state.AttackTarget}");
                            break;
                        }
                        goto case Stage.Feint;
                    case Stage.Feint:
                        state.Phase = Stage.Aim;
                        state.Until = w.Now + Tactics.GroupReleaseAimSeconds;
                        goto case Stage.Aim;
                    case Stage.Aim:
                        if (!SafeWindow(w, f, target, Fighter.Reach * 1.05f, false, true))
                        {
                            Recover(f, w.Now);
                            break;
                        }
                        Vector2 aim = Vector2.Normalize(target.Pos - f.Pos);
                        if (Vector2.Dot(f.Face, aim) < Tactics.GroupReleaseAimDot)
                        {
                            if (w.Now >= state.Until) Recover(f, w.Now);
                            break;
                        }
                        state.Phase = Stage.Release;
                        state.Until = w.Now + 0.16f;
                        state.Releases++;
                        state.LastSwingAt = w.Now;
                        state.PendingOutcome = true;
                        SimLog.Write($"[SWING] t={w.Now:F2} #{f.Id} target=#{state.AttackTarget}");
                        break;
                    case Stage.Release:
                        state.LastReleaseEnd = w.Now;
                        Recover(f, w.Now);
                        break;
                    case Stage.Block:
                        Recover(f, w.Now);
                        break;
                    case Stage.Recover:
                        state.Phase = Stage.Approach;
                        break;
                }
            }

            // A visible release can interrupt a windup, but not another
            // release. Defending never rewrites the committed matchup.
            foreach (Fighter f in w.Agents)
            {
                if (!f.Alive || f.IsPlayer || f.Id == w.PinnedId || f.Combat.Phase == Stage.Release
                    || f.Combat.Phase == Stage.Block) continue;
                Fighter threat = null;
                float nearest = float.MaxValue;
                foreach (Fighter a in w.Agents)
                {
                    if (!a.Alive || a.Team == f.Team || a.Combat.Phase != Stage.Release) continue;
                    Vector2 to = a.Pos - f.Pos;
                    float distance = to.Length();
                    if (distance < 0.01f || distance >= nearest || distance > Fighter.Reach + 0.25f) continue;
                    Vector2 bearing = to / distance;
                    if (!Tactics.CanGuard(true, false, a.Combat.AttackTarget == f.Id,
                            Vector2.Dot(f.Face, bearing), Vector2.Dot(a.Face, -bearing), distance, Fighter.Reach)
                        || !w.LineOfSight(f.Pos, a.Pos)) continue;
                    if (a.Combat.AttackTarget == f.Id && f.Committed != a.Id
                        && Commit.IsTemporaryTarget(a.Id, f.Id)
                        && Roll(f.Id, a.Combat.Attempts, (uint)a.Id + 71u) >= 0.60f - Tactics.TemporarySideSurprise)
                        continue;
                    nearest = distance;
                    threat = a;
                }
                if (threat == null) continue;
                f.Combat.Phase = Stage.Block;
                f.Combat.GuardAgainst = threat.Id;
                f.Combat.Until = Math.Max(w.Now + 0.12f, threat.Combat.Until);
                f.Combat.Blocks++;
                f.Combat.LastBlockAt = w.Now;
                SimLog.Write($"[BLOCK] t={w.Now:F2} #{f.Id} threat=#{threat.Id} kept=#{f.Committed}");
            }

            foreach (Fighter f in w.Agents)
            {
                if (!f.Combat.PendingOutcome) continue;
                f.Combat.PendingOutcome = false;
                Fighter target = w.ById(f.Combat.AttackTarget);
                bool through = target != null && !target.IsPlayer
                    && !(target.Combat.Phase == Stage.Block && target.Combat.GuardAgainst == f.Id);
                if (through) target.ShakenUntil = w.Now + 0.6f;
                if (through && Commit.RecordTemporaryHit(f.Id, target.Id))
                    SimLog.Write($"[TEMP-STATS] t={w.Now:F2} #{f.Id} opening=#{target.Id} attempts={Commit.TemporaryAttempts} simulatedSuccesses={Commit.TemporarySuccesses}");
            }

            foreach (Fighter f in w.Agents)
            {
                if (!f.Alive || f.IsPlayer || f.Id == w.PinnedId || f.Combat.Phase != Stage.Approach
                    || w.Now < f.Combat.NextAttackAt) continue;
                Fighter target = f.Committed >= 0 ? w.ById(f.Committed) : null;
                bool quick = target != null && Commit.WantsTemporaryQuick(f.Id, target.Id);
                if (!quick && w.Now - f.CommittedAt < ThinkDelay(f)) continue;
                if (!SafeWindow(w, f, target, Fighter.Reach, true, true)) continue;
                if (!quick && target.Combat.IsReady && target.Combat.AttackTarget == f.Id
                    && w.Now - target.Combat.ReadySince >= Tactics.HoldBiteAfterSeconds
                    && (f.Combat.LastBiteAttacker != target.Id || f.Combat.LastBiteAttempt != target.Combat.Attempts)
                    && StrikeLane(w, target, f, Fighter.Reach + 0.25f, 0.35f))
                {
                    f.Combat.LastBiteAttacker = target.Id;
                    f.Combat.LastBiteAttempt = target.Combat.Attempts;
                    if (Roll(f.Id, target.Combat.Attempts, (uint)target.Id + 37u) < Tactics.HoldBiteChance)
                    {
                        f.Combat.Phase = Stage.Block;
                        f.Combat.GuardAgainst = target.Id;
                        f.Combat.Until = w.Now + Tactics.HoldBiteGuardSeconds;
                        f.Combat.LastBlockAt = w.Now;
                        f.Combat.Blocks++;
                        f.ShakenUntil = w.Now + 0.6f;
                        SimLog.Write($"[BITE] t={w.Now:F2} #{f.Id} hold=#{target.Id}");
                        continue;
                    }
                }
                f.Combat.AttackTarget = target.Id;
                f.Combat.Phase = Stage.Ready;
                f.Combat.Attempts++;
                f.Combat.ReadySince = w.Now;
                f.Combat.Until = w.Now + 0.10f;
                float durationRoll = Roll(f.Id, f.Combat.Attempts, 19u);
                float kind = Roll(f.Id, f.Combat.Attempts, 7u);
                f.Combat.WillFeint = !quick && kind < 0.16f;
                float hold = f.Combat.WillFeint ? 0.17f
                    : kind < 0.34f ? Math.Min(0.68f, Tactics.LongAttackHold(durationRoll)) : Tactics.NormalAttackHold(durationRoll);
                if (quick)
                {
                    hold = 0.10f + Tactics.QuickAttackHoldSeconds;
                    Commit.MarkTemporaryQuickStarted(f.Id, target.Id);
                }
                f.Combat.ReleaseAt = w.Now + hold;
            }
        }

        public static bool CanTakeTemporaryAttack(World w, Fighter actor, Fighter target)
            => actor.Alive && !actor.IsPlayer && actor.Id != w.PinnedId && actor.Combat.Phase == Stage.Approach
                && w.Now >= actor.Combat.NextAttackAt && SafeWindow(w, actor, target, Fighter.Reach, true, true)
                && StrikeLane(w, actor, target, Fighter.Reach, 0.65f);

        private static bool SafeWindow(World w, Fighter actor, Fighter target, float reach, bool starting, bool avoidRelease)
        {
            if (actor.PriorityMove || !StrikeLane(w, actor, target, reach, starting ? 0.5f : -1f))
                return false;
            Vector2 pressure = Facing.Pressure(w, actor, out bool release);
            if (target.Id != actor.Committed && pressure.LengthSquared() > 0.0001f
                && Vector2.Dot(pressure, Vector2.Normalize(target.Pos - actor.Pos)) > 0.999f)
                pressure = Vector2.Zero;
            return !(avoidRelease && release)
                && actor.Map.ReleaseExposure(Tp(actor.Pos), target.Id, Tp(target.Pos), Fighter.Reach) <= 0.24f
                && Tactics.GroupViewSafe(Tp(actor.Face), Tp(target.Pos - actor.Pos), Tp(pressure));
        }

        private static Tactics.Point Tp(Vector2 v) => new Tactics.Point(v.X, v.Y);

        private static bool StrikeLane(World w, Fighter actor, Fighter target, float reach, float viewDot)
        {
            if (target == null || !target.Alive || target.Team == actor.Team) return false;
            Vector2 to = target.Pos - actor.Pos;
            float distance = to.Length();
            return distance >= 0.01f && distance <= reach && Vector2.Dot(actor.Face, to / distance) >= viewDot
                && w.LineOfSight(actor.Pos, target.Pos);
        }

        private static void Recover(Fighter f, float now)
        {
            f.Combat.Phase = Stage.Recover;
            f.Combat.Until = now + Tactics.ExchangeRecoverSeconds;
            f.Combat.NextAttackAt = Math.Max(f.Combat.NextAttackAt, now + Tactics.GroupResetSeconds(f.Id));
        }

        private static float ThinkDelay(Fighter f) => 0.05f + ((f.Id * 7 + f.Combat.Releases * 3 + f.Combat.Blocks) % 13) * 0.02f;

        private static float Roll(int id, int attempt, uint salt)
        {
            uint seed = unchecked((uint)id * 0x85ebca6bu + (uint)attempt * 0x9e3779b9u + salt);
            seed = unchecked((seed ^ (seed >> 16)) * 0x7feb352du);
            return (seed >> 8) * (1f / 16777216f);
        }
    }
}
