using System;
using System.Numerics;
using CombatAI;
using Tactics = CombatAI.ManagedGroupTactics;

namespace BattleBoard
{
    // The mod's free-facing policy, driven by the whiteboard exchange stages.
    internal static class Facing
    {
        private const float TurnRateDeg = 540f;   // degrees per second

        public static Vector2 Desired(World w, Targeting targeting, Fighter f)
        {
            Fighter target = f.Combat.IsAttacking ? w.ById(f.Combat.AttackTarget) : null;
            if (target?.Alive != true)
                target = f.Committed >= 0 ? w.ById(f.Committed) : null;
            bool hasTarget = target != null && target.Alive;
            Vector2 toTarget = hasTarget ? target.Pos - f.Pos : Vector2.Zero;
            float pd = toTarget.Length();
            var aim = Pd(toTarget);
            if (f.Combat.AimsSwing && w.ById(f.Combat.AttackTarget) is Fighter swing && swing.Alive)
                return swing.Pos - f.Pos;
            Vector2 guard = GuardBearing(w, f);
            if (f.PressurePlan.Look.Length > 0.01f)
            {
                var other = aim;
                if (f.Combat.GuardAgainst == f.Committed
                    && Attention(w, f, target, out _, out _) is Fighter exposed)
                    other = Tp(exposed.Pos - f.Pos);
                return FromPoint(guard.LengthSquared() < 0.0001f ? f.PressurePlan.Look
                    : PressureFootwork.GuardHeading(f.Map.Look, other, Tp(guard), f.PressurePlan.Look));
            }

            Vector2 front = Vector2.Zero;
            bool coordinated = targeting.GroupOrders.TryGetOrder(f.Id, out var order);
            if (coordinated)
                front = FromPoint(order.Station.Active ? order.Station.Forward
                    : order.LocalFrame.HasAllies && hasTarget ? order.LocalFrame.Forward : order.Forward);
            else if (targeting.Frontline.Frames.TryGetValue(f.Id, out var line)
                && line.HasAllies && !line.Rejoining)
                front = new Vector2(line.Forward.X, line.Forward.Y);

            Fighter secondary = Attention(w, f, target ?? NearestOpponent(w, f), out _, out var contact);
            Vector2 pressure = secondary == null ? Vector2.Zero : secondary.Pos - f.Pos;
            float range = Tactics.LocalMatchupRange(Fighter.Reach);

            // no commitment: watch the nearest enemy instead of nothing
            if (aim.Length < 0.001f)
            {
                Fighter nearestEnemy = NearestOpponent(w, f);
                if (nearestEnemy != null)
                    aim = Pd(nearestEnemy.Pos - f.Pos);
            }

            bool rejoining = coordinated && (order.Station.Active
                ? order.Station.Mode == CombatAI.ManagedBattleLine.Mode.Regroup
                : order.Stage == CombatAI.ManagedGroupCoordination.Phase.Rejoin);
            bool closingIn = hasTarget && pd <= range * (rejoining ? 1f : 1.5f);
            return FromPoint(Tactics.CombatFacing(f.Map.Look, aim, Tp(front), Tp(pressure), Tp(guard), false, closingIn, contact.Releasing));
        }

        internal static Vector2 GuardBearing(World w, Fighter f)
            => f.Combat.Phase == Exchange.Stage.Block
                && w.ById(f.Combat.GuardAgainst) is Fighter attacker && attacker.Alive
                ? attacker.Pos - f.Pos : Vector2.Zero;

        public static Vector2 Pressure(World w, Fighter f, out bool threatenedByRelease)
        {
            Fighter threat = Attention(w, f, NearestOpponent(w, f), out threatenedByRelease, out var contact);
            return threat == null || (contact.Distance > 2f * Fighter.Reach && (!contact.Approaching || contact.Arrival > 0.60f))
                ? Vector2.Zero : Vector2.Normalize(threat.Pos - f.Pos);
        }

        internal static Fighter NearestOpponent(World w, Fighter f)
        {
            if (w.ById(f.Committed) is Fighter committed && committed.Alive) return committed;
            Fighter nearest = null;
            float best = float.PositiveInfinity;
            foreach (Fighter e in w.Agents)
            {
                if (!e.Alive || e.Team == f.Team) continue;
                float distance = (e.Pos - f.Pos).LengthSquared();
                if (distance >= best) continue;
                nearest = e;
                best = distance;
            }
            return nearest;
        }

        internal static Fighter Attention(World w, Fighter f, Fighter target, out bool threatenedByRelease,
            out GroupPressureContact contact)
        {
            float best = float.NegativeInfinity;
            Fighter threat = null;
            bool hasTarget = target?.Alive == true;
            var aim = hasTarget ? Pd(target.Pos - f.Pos) : default;
            threatenedByRelease = false;
            contact = default;
            foreach (Fighter e in w.Agents)
            {
                if (!e.Alive || e.Team == f.Team) continue;
                Vector2 offset = e.Pos - f.Pos;
                float distance = offset.Length();
                if (distance <= 0.01f || distance > LocalFootMap.NearbyRange) continue;
                Vector2 bearing = offset / distance;
                float enemyDot = Vector2.Dot(e.Face, -bearing);
                bool aimed = e.Committed == f.Id || e.IsPlayer && enemyDot >= 0.75f;
                var reading = GroupPressureContact.Read(e.Id, Tp(offset), Tp(e.Pos), Tp(e.Vel), Tp(e.Face), Tp(f.Face),
                    Tactics.Point.Dot(aim, Tp(bearing)), Fighter.Reach, Fighter.Reach, aimed || e.Combat.AttackTarget == f.Id,
                    e.Committed < 0 || aimed || e.IsPlayer, e.Combat.IsReady, e.Combat.Phase == Exchange.Stage.Release, e.IsPlayer);
                threatenedByRelease |= reading.Releasing;
                if ((e == target && (f.Committed == e.Id || !reading.Releasing)) || reading.Score <= best) continue;
                best = reading.Score;
                threat = e;
                contact = reading;
            }
            return threat;
        }

        internal static bool ImminentAttack(Fighter foe, Fighter actor)
        {
            if (!foe.Alive) return false;
            Vector2 toActor = actor.Pos - foe.Pos;
            float distance = toActor.Length();
            if (distance <= 0.01f) return false;
            float aim = Vector2.Dot(foe.Face, toActor / distance);
            return Tactics.CanGuard(foe.Combat.Phase == Exchange.Stage.Release, foe.Combat.IsReady,
                foe.Combat.AttackTarget == actor.Id || foe.IsPlayer && aim >= 0.75f, 1f, aim, distance, Fighter.Reach);
        }

        // Rotate current facing toward desired at a limited rate.
        public static Vector2 Step(Vector2 current, Vector2 desired, float dt, float turnRateDeg = TurnRateDeg)
        {
            if (desired.LengthSquared() < 0.0001f) return current;
            desired = Vector2.Normalize(desired);
            if (current.LengthSquared() < 0.0001f) return desired;
            float maxTurn = turnRateDeg * MathF.PI / 180f * dt;
            float angle = MathF.Acos(Math.Clamp(Vector2.Dot(Vector2.Normalize(current), desired), -1f, 1f));
            if (angle <= maxTurn) return desired;
            float sign = current.X * desired.Y - current.Y * desired.X >= 0f ? 1f : -1f;
            return Rotate(Vector2.Normalize(current), sign * maxTurn);
        }

        private static Tactics.Point Pd(Vector2 v)
            => v.LengthSquared() > 0.0001f
                ? new Tactics.Point(Vector2.Normalize(v).X, Vector2.Normalize(v).Y)
                : default;
        private static Tactics.Point Tp(Vector2 v) => new Tactics.Point(v.X, v.Y);
        private static Vector2 FromPoint(Tactics.Point p) => new Vector2(p.X, p.Y);

        private static Vector2 Rotate(Vector2 v, float rad)
        {
            float c = MathF.Cos(rad), s = MathF.Sin(rad);
            return new Vector2(v.X * c - v.Y * s, v.X * s + v.Y * c);
        }
    }
}
