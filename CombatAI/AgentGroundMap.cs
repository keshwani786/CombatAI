using System;
using System.Collections.Generic;
using System.Text;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using Point = CombatAI.ManagedGroupTactics.Point;

namespace CombatAI
{
    internal sealed class AgentGroundMap
    {
        private const float ProbeInterval = 0.075f;
        private const float CacheAge = 0.12f;
        private const float CacheShift = 0.12f;
        private const int MaxGroundLogs = 24;
        private static int _groundLogs;
        private readonly GroundRay[] _ring = new GroundRay[8];
        private readonly GroundRay[] _recent = new GroundRay[4];
        private readonly MBList<Agent> _nearby = new MBList<Agent>();
        private readonly LocalFootMap _map = new LocalFootMap();
        private int _nextRay, _nextRecent;
        private float _rayAt = -1f, _nearbyAt = -1f;

        internal readonly struct GroundRay
        {
            internal readonly bool Sampled;
            internal readonly Vec3 Origin;
            internal readonly Vec2 Direction;
            internal readonly float Distance, Time;

            internal GroundRay(Vec3 origin, Vec2 direction, float distance, float time)
            {
                Sampled = true;
                Origin = origin;
                Direction = direction;
                Distance = distance;
                Time = time;
            }
        }

        internal Vec3 Position { get; private set; }
        internal Vec2 Look { get; private set; }
        internal Vec2 Heading { get; private set; }
        internal int GroundFace { get; private set; } = -1;
        internal IReadOnlyList<GroundRay> GroundRays => _ring;
        internal IReadOnlyList<Point> BodyPositions => _map.BodyPositions;
        internal LocalFootMap Local => _map;

        internal static void ResetLogBudget() => _groundLogs = 0;

        internal void Update(Agent agent, float now)
        {
            ReadPose(agent);
            if (_rayAt < 0f)
            {
                _nextRay = agent.Index & 7;
                _rayAt = now + ((agent.Index & 7) * (ProbeInterval / 8f));
            }

            if (now >= _nearbyAt)
            {
                _nearbyAt = now + LocalFootMap.RefreshSeconds;
                ReadOccupancy(agent);
                GroundFace = agent.GetCurrentNavigationFaceId();
            }
            if (now >= _rayAt)
            {
                _rayAt = now + ProbeInterval;
                _ring[_nextRay] = Trace(agent, ClearanceMath.RingDir(_nextRay), now);
                _nextRay = (_nextRay + 1) & 7;
            }
        }

        private void ReadPose(Agent agent)
        {
            Position = agent.Position;
            Look = agent.LookDirection.AsVec2;
            Heading = agent.GetMovementDirection();
            if (Heading.LengthSquared < 0.0001f) Heading = agent.Frame.rotation.f.AsVec2;
            _map.SetPose(new Point(Position.x, Position.y), Position.z,
                new Point(Look.x, Look.y), new Point(Heading.x, Heading.y));
        }

        private void ReadOccupancy(Agent agent)
        {
            _map.ClearOccupancy();
            agent.Mission.GetNearbyAgents(Position.AsVec2, LocalFootMap.NearbyRange, _nearby);
            foreach (Agent other in _nearby)
            {
                if (other == null || other == agent || other.Mission != agent.Mission || !other.IsActive())
                    continue;
                Vec3 at = other.Position;
                _map.Observe(other.Index, new Point(at.x, at.y), at.z, agent.IsEnemyOf(other));
            }
        }

        internal float FriendlyAhead(Vec2 unit) => _map.FriendlyAhead(new Point(unit.x, unit.y));

        internal float GroundFree(Agent agent, Vec2 unit, float now)
        {
            foreach (GroundRay sample in _recent)
                if (CanReuse(sample, unit, now)) return Remaining(sample, unit);
            foreach (GroundRay sample in _ring)
                if (CanReuse(sample, unit, now)) return Remaining(sample, unit);
            GroundRay fresh = Trace(agent, unit, now);
            _recent[_nextRecent] = fresh;
            _nextRecent = (_nextRecent + 1) & 3;
            return fresh.Distance;
        }

        private float Remaining(GroundRay ray, Vec2 unit)
            => Math.Max(0f, ray.Distance - Math.Max(0f, Vec2.DotProduct((Position - ray.Origin).AsVec2, unit)));

        private bool CanReuse(GroundRay ray, Vec2 unit, float now)
            => ray.Sampled && now >= ray.Time && now - ray.Time <= CacheAge
                && (Position - ray.Origin).LengthSquared <= CacheShift * CacheShift
                && Vec2.DotProduct(unit, ray.Direction) >= 0.9995f;

        private GroundRay Trace(Agent agent, Vec2 unit, float now)
        {
            float distance = float.NaN;
            if (unit.LengthSquared > 0.01f)
            {
                try
                {
                    Vec2 goal = Position.AsVec2 + unit * FootMovement.GroundProbeRange;
                    Vec2 reached = agent.FindLongestDirectMoveToPosition(goal, true, false, out bool nativeFlag);
                    // The native shim can set this flag on a clear result.
                    // Use the returned point, as the existing clearance probe does.
                    if (reached.x != 0f || reached.y != 0f || Position.x == 0f && Position.y == 0f)
                    {
                        Vec2 offset = reached - Position.AsVec2;
                        distance = FootMovement.StraightClearance(new Point(unit.x, unit.y),
                            new Point(offset.x, offset.y), FootMovement.GroundProbeRange);
                    }
                    if (_groundLogs < MaxGroundLogs)
                    {
                        _groundLogs++;
                        CombatAiLog.Log(FormattableString.Invariant(
                            $"[GROUND] #{agent.Index} dir=({unit.x:F2},{unit.y:F2}) goal=({goal.x:F2},{goal.y:F2}) reached=({reached.x:F2},{reached.y:F2}) flag={(nativeFlag ? 1 : 0)} clear={distance:F2}"));
                    }
                }
                catch (Exception error)
                {
                    if (_groundLogs < MaxGroundLogs)
                    {
                        _groundLogs++;
                        CombatAiLog.Log($"[GROUND] #{agent.Index} probe failed: {error.GetType().Name}");
                    }
                }
            }
            return new GroundRay(Position, unit, distance, now);
        }

        internal string Describe(Agent agent, float now)
        {
            ReadPose(agent);
            ReadOccupancy(agent);
            GroundFace = agent.GetCurrentNavigationFaceId();
            var text = new StringBuilder(FormattableString.Invariant(
                $"[SPACE] #{agent.Index} pos=({Position.x:F2},{Position.y:F2},{Position.z:F2}) navFace={GroundFace} look=({Look.x:F2},{Look.y:F2}) moveHeading=({Heading.x:F2},{Heading.y:F2})"));
            for (int i = 0; i < _ring.Length; i++)
            {
                GroundRay ray = Trace(agent, ClearanceMath.RingDir(i), now);
                _ring[i] = ray;
                text.AppendLine().Append(FormattableString.Invariant(
                    $"[SPACE] worldYaw={i * 45} ground={ray.Distance:F2}"));
            }
            foreach (LocalFootMap.Occupant body in _map.Occupants)
                text.AppendLine().Append(FormattableString.Invariant(
                    $"[SPACE] #{body.Id} hostile={body.Hostile} pos=({body.Position.X:F2},{body.Position.Y:F2},{body.Height:F2})"));
            return text.ToString();
        }
    }
}
