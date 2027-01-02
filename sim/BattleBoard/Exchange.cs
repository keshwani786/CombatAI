using System;
using System.Collections.Generic;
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
            public Dictionary<int, (int Attempt, float End, bool Allowed)> DefenseRolls;
            public bool IsReady => Phase == Stage.Ready || Phase == Stage.Hold || Phase == Stage.Feint || Phase == Stage.Aim;
            public bool IsAttacking => IsReady || Phase == Stage.Release;
            public bool AimsSwing => Phase == Stage.Release;
        }

        public static void Tick(World w)
        {
            BlockIncoming(w);
            foreach (Fighter f in w.Agents)
            {
                if (!f.Alive) continue;
                ref State state = ref f.Combat;
                if (f.IsPlayer) { state.Phase = Stage.Approach; continue; }
                Fighter target = w.ById(state.AttackTarget);
                if (state.IsReady)
                {
                    target = ReadyTarget(w, f, target);
                    if (f.Id == w.PinnedId || target == null)
                        Recover(w, f);
                    else
                        state.AttackTarget = target.Id;
                }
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
                            BiteFeint(w, f, target);
                            break;
                        }
                        goto case Stage.Feint;
                    case Stage.Feint:
                        // Not the moment yet: stay loaded instead of throwing it away.
                        if (!SafeWindow(w, f, target, false, true))
                        {
                            state.Phase = Stage.Hold;
                            state.Until = w.Now + 0.05f;
                            break;
                        }
                        state.Phase = Stage.Aim;
                        goto case Stage.Aim;
                    case Stage.Aim:
                        if (!SafeWindow(w, f, target, false, true))
                        {
                            state.Phase = Stage.Hold;
                            state.Until = w.Now + 0.05f;
                            break;
                        }
                        Vector2 aim = Vector2.Normalize(target.Pos - f.Pos);
                        if (Vector2.Dot(f.Face, aim) < Tactics.GroupReleaseAimDot)
                            break;
                        state.Phase = Stage.Release;
                        state.Until = w.Now + 0.16f;
                        state.Releases++;
                        state.LastSwingAt = w.Now;
                        state.PendingOutcome = true;
                        SimLog.Write($"[SWING] t={w.Now:F2} #{f.Id} target=#{state.AttackTarget} dist={(target.Pos - f.Pos).Length():F2} " +
                            $"targetStage={target.Combat.Phase} faceErr={MathF.Abs(MathF.Atan2(target.Pos.Y - f.Pos.Y, target.Pos.X - f.Pos.X) * 180f / MathF.PI - MathF.Atan2(f.Face.Y, f.Face.X) * 180f / MathF.PI):F0}");
                        break;
                    case Stage.Release:
                        state.LastReleaseEnd = w.Now;
                        Recover(w, f);
                        break;
                    case Stage.Block:
                        Recover(w, f);
                        break;
                    case Stage.Recover:
                        state.Phase = Stage.Approach;
                        break;
                }
            }

            BlockIncoming(w);

            foreach (Fighter f in w.Agents)
            {
                if (!f.Combat.PendingOutcome) continue;
                f.Combat.PendingOutcome = false;
                Fighter target = w.ById(f.Combat.AttackTarget);
                bool blocked = target != null && target.Combat.Phase == Stage.Block && target.Combat.GuardAgainst == f.Id;
                bool through = target != null && !target.IsPlayer && !blocked;
                SimLog.Write($"[HIT] t={w.Now:F2} #{f.Id} -> #{f.Combat.AttackTarget} {(blocked ? "blocked" : through ? "landed" : "no-effect")} " +
                    $"dist={(target != null ? (target.Pos - f.Pos).Length() : -1f):F2}");
                if (through) target.ShakenUntil = w.Now + 0.6f;
                if (through && Commit.RecordTemporaryHit(f.Id, target.Id))
                    SimLog.Write($"[TEMP-STATS] t={w.Now:F2} #{f.Id} opening=#{target.Id} attempts={Commit.TemporaryAttempts} simulatedSuccesses={Commit.TemporarySuccesses}");
            }

            foreach (Fighter f in w.Agents)
            {
                if (!f.Alive || f.IsPlayer || f.Id == w.PinnedId || f.Combat.Phase != Stage.Approach) continue;
                Fighter target = f.Committed >= 0 ? w.ById(f.Committed) : null;
                bool quick = target != null && Commit.WantsTemporaryQuick(f.Id, target.Id);
                if (!SafeWindow(w, f, target, true, false)) continue;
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
                Read(w, f, target, out int swingsAtMe, out bool opening);
                if (!quick && (w.Now < f.Combat.NextAttackAt
                    || w.Now - f.CommittedAt < ThinkDelay(f) * Tactics.Tempo(swingsAtMe, opening))) continue;
                f.Combat.AttackTarget = target.Id;
                f.Combat.Phase = Stage.Ready;
                f.Combat.Attempts++;
                f.Combat.ReadySince = w.Now;
                f.Combat.Until = w.Now + 0.10f;
                float durationRoll = Roll(f.Id, f.Combat.Attempts, 19u);
                float kind = Roll(f.Id, f.Combat.Attempts, 7u);
                f.Combat.WillFeint = !quick && kind < Tactics.FeintShare;
                float hold = f.Combat.WillFeint ? 0.17f
                    : kind < Tactics.FeintShare + Tactics.HeldShare
                        ? Math.Min(Tactics.LongHoldCap, Tactics.LongAttackHold(durationRoll))
                        : Tactics.NormalAttackHold(durationRoll);
                if (quick)
                {
                    hold = 0.10f + Tactics.QuickAttackHoldSeconds;
                    Commit.MarkTemporaryQuickStarted(f.Id, target.Id);
                }
                f.Combat.ReleaseAt = w.Now + hold;
            }
        }

        // Existing incoming releases get first refusal, before a loaded
        // attack decides to release. Repeated reads reuse the same roll.
        private static void BlockIncoming(World w)
        {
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
                    f.Combat.DefenseRolls ??= new Dictionary<int, (int, float, bool)>();
                    if (!f.Combat.DefenseRolls.TryGetValue(a.Id, out var decision)
                        || decision.Attempt != a.Combat.Attempts || decision.End != a.Combat.Until)
                    {
                        decision = (a.Combat.Attempts, a.Combat.Until,
                            Roll(f.Id, a.Combat.Attempts, (uint)a.Id + 71u) < Tactics.GroupBlockChance);
                        f.Combat.DefenseRolls[a.Id] = decision;
                    }
                    if (!decision.Allowed) continue;
                    nearest = distance;
                    threat = a;
                }
                if (threat == null) continue;
                f.Combat.Phase = Stage.Block;
                f.Combat.GuardAgainst = threat.Id;
                f.Combat.Until = Math.Max(w.Now + 0.12f, threat.Combat.Until);
                f.Combat.Blocks++;
                f.Combat.LastBlockAt = w.Now;
                SimLog.Write($"[BLOCK] t={w.Now:F2} #{f.Id} threat=#{threat.Id} dist={(threat.Pos - f.Pos).Length():F2} kept=#{f.Committed}");
            }

        }

        private static Fighter ReadyTarget(World w, Fighter actor, Fighter target)
        {
            float distance = target?.Alive == true ? (target.Pos - actor.Pos).Length() : float.MaxValue;
            if (distance <= 1.05f * Fighter.Reach) return target;
            Fighter next = null;
            float best = 1.05f * Fighter.Reach;
            foreach (Fighter enemy in w.Agents)
            {
                float d = (enemy.Pos - actor.Pos).Length();
                if (!enemy.Alive || enemy.Team == actor.Team || d <= 0.01f || d > best) continue;
                next = enemy;
                best = d;
            }
            return next ?? (distance <= Tactics.GroupHoldReach * Fighter.Reach ? target : null);
        }

        public static bool CanTakeTemporaryAttack(World w, Fighter actor, Fighter target)
        {
            return actor.Id != w.PinnedId && actor.Combat.Phase == Stage.Approach && CanAimTemporaryAttack(w, actor, target);
        }

        public static bool CanAimTemporaryAttack(World w, Fighter actor, Fighter target)
        {
            if (!actor.Alive || actor.IsPlayer || !StrikeLane(w, actor, target, Fighter.Reach * 1.15f, 0.3f)) return false;
            Vector2 pressure = PressureBeside(w, actor, target, out bool release);
            return !release && Clear(actor, target, pressure);
        }

        // Loading is free: a block cancels it, so only the release is held to
        // the view and exposure checks.
        private static bool SafeWindow(World w, Fighter actor, Fighter target, bool starting, bool releasing)
        {
            float limit = releasing ? 1.05f : starting ? Tactics.GroupStartReach : Tactics.GroupHoldReach;
            if (!StrikeLane(w, actor, target, Fighter.Reach * limit, starting ? 0.17f : -1f)) return false;
            Vector2 pressure = PressureBeside(w, actor, target, out bool release);
            if (releasing) return !release && Clear(actor, target, pressure);
            return !release || pressure.LengthSquared() < 0.0001f
                || Vector2.Dot(actor.Face, Vector2.Normalize(pressure)) >= 0.17f;
        }

        private static Vector2 PressureBeside(World w, Fighter actor, Fighter target, out bool release)
        {
            Vector2 pressure = Facing.Pressure(w, actor, out release);
            return target.Id != actor.Committed && pressure.LengthSquared() > 0.0001f
                && Vector2.Dot(pressure, Vector2.Normalize(target.Pos - actor.Pos)) > 0.999f
                ? Vector2.Zero : pressure;
        }

        private static bool Clear(Fighter actor, Fighter target, Vector2 pressure)
            => actor.Map.ReleaseExposure(Tp(actor.Pos), target.Id, Tp(target.Pos), Fighter.Reach) <= 0.24f
                && Tactics.GroupViewSafe(Tp(actor.Face), Tp(target.Pos - actor.Pos), Tp(pressure));

        // What the enemies around me are doing, the target's neighbours included.
        private static void Read(World w, Fighter actor, Fighter target,
            out int swingsAtMe, out bool opening)
        {
            swingsAtMe = 0;
            opening = false;
            foreach (Fighter e in w.Agents)
            {
                if (!e.Alive || e.Team == actor.Team) continue;
                Vector2 to = actor.Pos - e.Pos;
                float distance = to.Length();
                if (distance <= 0.01f || distance > Fighter.Reach * Tactics.GroupStartReach) continue;
                bool attacking = e.Combat.IsAttacking;
                bool aimed = e.Committed == actor.Id || attacking && e.Combat.AttackTarget == actor.Id;
                if (attacking && aimed && distance <= Fighter.Reach + 0.5f) swingsAtMe++;
                if (!Tactics.Opening(e.Combat.Phase == Stage.Block, attacking, aimed,
                        Vector2.Dot(e.Face, to / distance))) continue;
                opening = true;
            }
        }

        private static void BiteFeint(World w, Fighter feinter, Fighter victim)
        {
            if (victim == null || !victim.Alive || victim.IsPlayer || victim.Id == w.PinnedId
                || victim.Combat.IsAttacking || victim.Combat.Phase == Stage.Block
                || !StrikeLane(w, victim, feinter, Fighter.Reach + 0.25f, 0.35f)
                || Roll(victim.Id, feinter.Combat.Attempts, (uint)feinter.Id + 53u) >= Tactics.FeintBiteChance) return;
            victim.Combat.Phase = Stage.Block;
            victim.Combat.GuardAgainst = feinter.Id;
            victim.Combat.Until = w.Now + Tactics.HoldBiteGuardSeconds;
            victim.Combat.LastBlockAt = w.Now;
            victim.Combat.Blocks++;
            victim.ShakenUntil = w.Now + 0.6f;
            SimLog.Write($"[BITE] t={w.Now:F2} #{victim.Id} feint=#{feinter.Id}");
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

        private static void Recover(World w, Fighter f)
        {
            Read(w, f, w.ById(f.Combat.AttackTarget), out int swingsAtMe, out bool opening);
            f.Combat.Phase = Stage.Recover;
            f.Combat.Until = w.Now + Tactics.ExchangeRecoverSeconds;
            f.Combat.NextAttackAt = Math.Max(f.Combat.NextAttackAt,
                w.Now + Tactics.GroupResetSeconds(f.Id) * Tactics.Tempo(swingsAtMe, opening));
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
