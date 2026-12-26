using System;
using System.Collections.Generic;
using Point = CombatAI.ManagedGroupTactics.Point;

namespace CombatAI
{
    // World-space pose and occupation are portable. Each host supplies its own
    // observations; the terrain layer is not part of the body map.
    internal sealed class LocalFootMap
    {
        internal const float NearbyRange = 6f;
        private const float BodyRange = 3.5f;
        internal const float RefreshSeconds = 0.15f;
        internal const float CellSize = 0.5f;
        internal const float FloorTolerance = 1.2f;
        private readonly List<Occupant> _occupants = new List<Occupant>(8);
        private readonly List<Point> _bodyPositions = new List<Point>(8);

        internal readonly struct Occupant
        {
            internal readonly int Id;
            internal readonly Point Position;
            internal readonly float Height;
            internal readonly bool Hostile;

            internal Occupant(int id, Point position, float height, bool hostile)
            { Id = id; Position = position; Height = height; Hostile = hostile; }
        }

        internal Point Position { get; private set; }
        internal Point Look { get; private set; }
        internal Point Heading { get; private set; }
        private float Height { get; set; }
        internal IReadOnlyList<Occupant> Occupants => _occupants;
        internal IReadOnlyList<Point> BodyPositions => _bodyPositions;

        internal static (int X, int Y) CellAt(Point position)
            => ((int)Math.Floor(position.X / CellSize), (int)Math.Floor(position.Y / CellSize));

        internal void SetPose(Point position, float height, Point look, Point heading)
        {
            Position = position;
            Height = height;
            Look = look;
            Heading = heading;
        }

        internal void ClearOccupancy()
        {
            _occupants.Clear();
            _bodyPositions.Clear();
        }

        internal void Observe(int id, Point position, float height, bool hostile)
        {
            float distance = (position - Position).Length;
            if (distance > NearbyRange) return;
            _occupants.Add(new Occupant(id, position, height, hostile));
            if (distance <= BodyRange && Math.Abs(height - Height) <= FloorTolerance) _bodyPositions.Add(position);
        }

        internal float FriendlyAhead(Point unit)
        {
            float nearest = -1f;
            foreach (Occupant body in _occupants)
            {
                if (body.Hostile || Math.Abs(body.Height - Height) > FloorTolerance) continue;
                Point offset = body.Position - Position;
                float distance = offset.Length;
                if (distance < 0.01f || distance > 2f || Point.Dot(offset, unit) <= 0.87f * distance) continue;
                if (nearest < 0f || distance < nearest) nearest = distance;
            }
            return nearest;
        }

        internal bool CorridorFree(Point step)
        {
            float distance = step.Length;
            if (distance < 0.01f) return true;
            Point unit = step / distance;
            foreach (Point body in _bodyPositions)
            {
                Point offset = body - Position;
                float along = Point.Dot(offset, unit);
                if (along <= 0f) continue; // Already crowded: allow moving away.
                float room = Math.Min(0.64f, offset.Length) - 0.02f;
                if ((offset - unit * Math.Min(along, distance)).Length < room) return false;
            }
            return true;
        }

        internal bool KeepsRearCovered(Point step, Point target, bool hasTarget, int targetId,
            Point threat, bool hasThreat, Point guard, float reach, bool urgent = false)
        {
            if (step.Length < 0.01f) return true;
            Point middle = Position + step * 0.5f;
            Point end = Position + step;
            Point look = Look.Unit;
            Point aim = hasTarget ? (target - Position).Unit : default;
            Point middleAim = hasTarget ? (target - middle).Unit : default;
            Point endAim = hasTarget ? (target - end).Unit : default;
            bool engaged = hasTarget && Math.Min((target - middle).Length,
                Math.Min((target - Position).Length, (target - end).Length)) <= 1.5f * reach;
            float radius = 1.75f * reach;
            bool tracksGuard = hasThreat && guard.Length > 0.01f
                && Point.Dot(guard.Unit, (threat - Position).Unit) > 0.99f;
            Point FightLook(Point at)
            {
                Point pressure = hasThreat ? threat - at : default;
                Point toGuard = tracksGuard ? pressure : guard;
                if (!engaged && toGuard.Length < 0.01f && !hasThreat) return look;
                return ManagedGroupTactics.CombatFacing(look, engaged ? target - at : default,
                    look, pressure, toGuard, false, engaged, urgent);
            }
            Point settled = FightLook(Position), middleLook = FightLook(middle), endLook = FightLook(end);

            bool Worsens(Point enemy, Point before, Point during, Point after)
            {
                if (before.Length < 0.01f) return false;
                float initial = RearRisk(before, enemy - Position, radius, reach);
                float limit = Math.Max(0.18f, initial + 0.09f);
                return RearRisk(during, enemy - middle, radius, reach) > limit
                    || RearRisk(after, enemy - end, radius, reach) > limit;
            }

            // Check each enemy independently: improving one blind spot must
            // not hide a new one. Test both the observed and the required headings.
            bool Exposes(Point enemy, bool primary)
                => Worsens(enemy, look, look, look) || Worsens(enemy, settled, middleLook, endLook)
                    || engaged && !primary && Worsens(enemy, aim, middleAim, endAim);

            if (hasTarget && Exposes(target, true) || hasThreat && Exposes(threat, false)) return false;
            foreach (Occupant body in _occupants)
                if (body.Hostile && body.Id != targetId && Math.Abs(body.Height - Height) <= FloorTolerance
                    && Exposes(body.Position, false))
                    return false;
            return true;
        }

        private static float RearRisk(Point heading, Point offset, float radius, float reach)
        {
            float distance = offset.Length;
            if (distance >= radius || distance <= 0.01f) return 0f;
            float rear = -Point.Dot(heading, offset / distance);
            return Math.Max(0f, rear) * Math.Min(1f, (radius - distance) / (0.45f * reach));
        }

        internal float SupportDistance(Point at)
        {
            float distance = BodyRange;
            foreach (Occupant body in _occupants)
                if (!body.Hostile && Math.Abs(body.Height - Height) <= FloorTolerance)
                    distance = Math.Min(distance, (body.Position - at).Length);
            return distance;
        }

        internal bool CoversOtherEnemies(Point middle, Point end, Point middleLook, Point endLook,
            int targetId, int threatId, float reach)
        {
            float radius = 1.75f * reach;
            foreach (Occupant body in _occupants)
            {
                if (!body.Hostile || body.Id == targetId || body.Id == threatId
                    || Math.Abs(body.Height - Height) > FloorTolerance) continue;
                float limit = Math.Max(0.18f, RearRisk(Look.Unit, body.Position - Position, radius, reach) + 0.09f);
                if (RearRisk(middleLook, body.Position - middle, radius, reach) > limit
                    || RearRisk(endLook, body.Position - end, radius, reach) > limit)
                    return false;
            }
            return true;
        }

        internal float ReleaseExposure(Point at, int targetId, Point target, float reach)
            => ReleaseExposure(at, targetId, target, reach, out _);

        internal float ReleaseExposure(Point at, int targetId, Point target, float reach, out Occupant worstBody)
        {
            worstBody = default;
            Point aim = target - at;
            if (aim.Length <= 0.01f) return 0f;
            aim = aim.Unit;
            float worst = 0f;
            float radius = 1.5f * reach;
            foreach (Occupant body in _occupants)
            {
                if (!body.Hostile || body.Id == targetId || Math.Abs(body.Height - Height) > FloorTolerance) continue;
                Point offset = body.Position - at;
                float distance = offset.Length;
                if (distance <= 0.01f || distance >= radius) continue;
                float dot = Point.Dot(aim, offset / distance);
                if (dot >= 0.1f) continue;
                float risk = (0.1f - dot) * Math.Min(1f, (radius - distance) / (0.4f * reach));
                if (risk <= worst) continue;
                worst = risk;
                worstBody = body;
            }
            return worst;
        }
    }

    internal static class FootMovement
    {
        internal const float GroundProbeRange = 1.5f;
        internal const float MarchSideAngle = 0.96f;

        internal static float FightProbe(float goalDistance) => Math.Min(1.15f, goalDistance);

        internal static bool FriendBlocks(float distance, float goalDistance)
            => distance > 0f && distance < goalDistance - 0.35f;

        internal static float SideRoom(float ground, float friend)
            => friend < 0f ? ground : Math.Min(ground, Math.Max(0f, friend - 0.45f));

        internal static int PickSide(int id, float left, float right)
            => left > right + 0.05f ? 1 : right > left + 0.05f ? -1 : (id & 1) == 0 ? 1 : -1;

        // The direct-move probe can slide along an obstacle. A point off the
        // requested ray doesn't guarantee clearance along that ray.
        internal static float StraightClearance(Point unit, Point reached, float range)
        {
            float along = Point.Dot(unit, reached);
            if (float.IsNaN(along) || float.IsInfinity(along)) return float.NaN;
            if ((reached - unit * along).Length > 0.08f) return 0f;
            return Math.Max(0f, Math.Min(along, range));
        }

        internal static Point LimitStep(Point wish, float goalDistance, float groundDistance, Point velocity)
        {
            float pace = wish.Length;
            if (pace < 0.001f || float.IsNaN(groundDistance)) return default;
            Point direction = wish / pace;
            float room = Math.Min(goalDistance, groundDistance - 0.08f);
            // ai150 coasted up to ~0.2 m at full input. Use a braking margin,
            // then resample position next tick rather than predicting a landing.
            float speed = Math.Max(0f, Point.Dot(velocity, direction));
            if (room < 0.08f || room <= speed * 0.08f) return default;
            float cap = Math.Min(1f, room / 0.55f);
            if (cap < 0.22f && cap < pace) return default; // below useful stick input
            return direction * Math.Min(pace, cap);
        }

        internal static Point LocalInput(Point worldWish, Point currentHeading)
        {
            float length = currentHeading.Length;
            if (length < 0.001f) return default;
            Point forward = currentHeading / length;
            return new Point(worldWish.X * forward.Y - worldWish.Y * forward.X, Point.Dot(worldWish, forward));
        }
    }

    internal readonly struct GroupPressureContact
    {
        internal readonly int Id;
        internal readonly Point Position, Velocity;
        internal readonly float Distance, Reach, Arrival, Score;
        internal readonly bool Approaching, Imminent, Releasing;

        private GroupPressureContact(int id, Point position, Point velocity, float distance, float reach,
            float arrival, float score, bool approaching, bool imminent, bool releasing)
        {
            Id = id; Position = position; Velocity = velocity;
            Distance = distance; Reach = reach; Arrival = arrival; Score = score;
            Approaching = approaching; Imminent = imminent; Releasing = releasing;
        }

        internal static GroupPressureContact Read(int id, Point offset, Point position, Point velocity,
            Point enemyLook, Point view, float targetDot, float reach, float enemyReach, bool aimed,
            bool canApproach, bool ready, bool releasing, bool player)
        {
            float distance = offset.Length;
            Point bearing = offset.Unit;
            float enemyDot = Point.Dot(enemyLook, bearing * -1f);
            bool imminent = ManagedGroupTactics.CanGuard(releasing, ready, aimed, 1f, enemyDot, distance, enemyReach);
            bool release = imminent && releasing;
            float closing = canApproach ? Point.Dot(velocity * -1f, bearing) : 0f;
            float arrival = closing > 0.75f ? Math.Max(0f, distance - enemyReach - 0.25f) / closing : float.PositiveInfinity;
            bool approaching = arrival <= 1.1f && enemyDot >= (player ? 0.20f : 0.50f)
                && closing >= velocity.Length * 0.50f;
            float score = ManagedGroupTactics.GroupAttentionScore(distance, 2f * reach, Point.Dot(view, bearing),
                aimed || imminent, closing, enemyDot, release);
            // A credible closing flank gets attention while there is still time to step.
            if (approaching && targetDot < 0.45f)
                score = Math.Max(score, 1.55f - 0.65f * arrival) + (player ? 0.30f : 0.10f);
            return new GroupPressureContact(id, position, velocity, distance, enemyReach, arrival, score,
                approaching, imminent, release);
        }

        internal Point At(float seconds)
        {
            Point lead = Velocity * seconds;
            return Position + (lead.Length > 1.15f ? lead.Unit * 1.15f : lead);
        }
    }

    internal struct PressureFootwork
    {
        private const float Horizon = 0.5f;
        private const float OpenView = 0.25f;
        private Point _destination;
        private float _until;
        private int _targetId, _threatId;

        internal readonly struct Plan
        {
            internal readonly Point Step, Look;
            internal readonly float Coverage;
            internal Plan(Point step, Point look, float coverage) { Step = step; Look = look; Coverage = coverage; }
        }

        internal bool Choose(LocalFootMap map, float now, int targetId, Point target, Point targetVelocity,
            GroupPressureContact threat, float reach, Func<Point, bool> routeFree, out Plan plan)
        {
            plan = default;
            Point self = map.Position, a = target - self, b = threat.Position - self;
            Point look = map.Look.Length > 0.01f ? map.Look.Unit : a.Unit;
            float spread = Point.Dot(a.Unit, b.Unit);
            bool reachableThreat = threat.Imminent || threat.Approaching || b.Length <= 1.5f * reach;
            if (a.Length < 0.01f || b.Length < 0.01f || a.Length > 2.2f * reach
                || !reachableThreat || spread >= 0.45f
                || (!threat.Imminent && !threat.Approaching && spread >= -0.10f))
            {
                _until = 0f;
                return false;
            }

            Point targetLead = targetVelocity * Horizon;
            if (targetLead.Length > 0.8f) targetLead = targetLead.Unit * 0.8f;
            Point midTarget = target + targetLead * 0.5f, endTarget = target + targetLead;
            Point midThreat = threat.At(Horizon * 0.5f), endThreat = threat.At(Horizon);
            float nearest = Math.Min(a.Length, b.Length);
            float support = map.SupportDistance(self);
            Point flank = (a.Unit - b.Unit).Unit;
            Point side = new Point(-flank.Y, flank.X);
            float minCurrentA = Math.Min(0f, Point.Dot(look, a.Unit)) - 0.07f;
            float minCurrentB = Math.Min(0f, Point.Dot(look, b.Unit)) - 0.07f;

            float Score(Point delta, out Plan candidate)
            {
                Point mid = self + delta * 0.5f, end = self + delta;
                Point ma = midTarget - mid, mb = midThreat - mid;
                Point ea = endTarget - end, eb = endThreat - end;
                float clearance = Math.Min(ea.Length, eb.Length);
                candidate = default;
                if (delta.Length > 0.01f && Math.Min(clearance, Math.Min(ma.Length, mb.Length))
                    < Math.Min(0.76f, nearest - 0.06f))
                    return float.NegativeInfinity;

                Point preferred = delta.Length > 0.01f ? delta.Unit * -1f : look;
                Point endLook = Watch(look, ea, eb, preferred, false);
                Point midLook = Watch(look, ma, mb, endLook, threat.Releasing);
                Point startLook = Watch(look, a, b, midLook, threat.Releasing);
                if (delta.Length < 0.01f && !threat.Releasing && Coverage(startLook, a, b) < 0.12f
                    && Math.Max(Point.Dot(look, a.Unit), Point.Dot(look, b.Unit)) > 0.50f)
                    startLook = look;
                float endCover = Coverage(endLook, ea, eb);
                float midCover = Coverage(midLook, ma, mb);
                // Until the feet make room, don't take the shorter turn by
                // swinging across the back of an opponent already in view.
                Point turnMid = (look + startLook).Unit;
                if (turnMid.Length < 0.01f) turnMid = midLook;
                bool blindTurn = !threat.Releasing
                    && (Point.Dot(turnMid, a.Unit) < minCurrentA || Point.Dot(turnMid, b.Unit) < minCurrentB);
                if (blindTurn || !map.CoversOtherEnemies(self, self, turnMid, startLook, targetId, threat.Id, reach))
                    startLook = turnMid = look;
                if (delta.Length > 0.01f && !threat.Releasing
                    && (Point.Dot(turnMid, ma.Unit) < minCurrentA || Point.Dot(turnMid, mb.Unit) < minCurrentB))
                    return float.NegativeInfinity;
                if (!map.CoversOtherEnemies(mid, end, midLook, endLook, targetId, threat.Id, reach))
                {
                    if (delta.Length > 0.01f) return float.NegativeInfinity;
                    startLook = look;
                }
                candidate = new Plan(delta, startLook, endCover);
                float releaseRisk = eb.Length < 1.5f * reach ? Math.Max(0f, 0.17f - Point.Dot(ea.Unit, eb.Unit)) : 0f;
                return 2.6f * endCover + 1.15f * midCover + 0.40f * Coverage(startLook, a, b)
                    + 0.65f * Math.Min(clearance, reach) + 0.45f * (support - map.SupportDistance(end))
                    - 0.20f * Math.Max(0f, ea.Length - 1.35f * reach)
                    - 0.36f * releaseRisk - 0.20f * delta.Length;
            }

            bool Clear(Point delta) => map.CorridorFree(delta) && routeFree(delta);
            float baseline = Score(default, out plan);
            bool same = targetId == _targetId && threat.Id == _threatId;
            Point previous = _destination - self;
            if (same && now < _until && previous.Length > 0.13f
                && Score(previous, out var keep) >= baseline + 0.04f && Clear(previous))
            {
                plan = keep;
                return true;
            }

            float best = baseline + 0.12f;
            for (int i = 0; i < 8; i++)
            {
                float angle = i * (float)Math.PI / 4f;
                Point unit = side * (float)Math.Cos(angle) + flank * (float)Math.Sin(angle);
                for (int size = 0; size < 3; size++)
                {
                    Point delta = unit * (size == 0 ? 1.25f : size == 1 ? 0.70f : 0.32f);
                    float score = Score(delta, out var candidate);
                    if (score <= best || !Clear(delta)) continue;
                    plan = candidate;
                    best = score;
                }
            }
            _targetId = targetId;
            _threatId = threat.Id;
            _destination = self + plan.Step;
            _until = now + (plan.Step.Length > 0.01f ? 0.28f : 0f);
            return true;
        }

        private static float Coverage(Point look, Point a, Point b)
            => Math.Min(Point.Dot(look, a.Unit), Point.Dot(look, b.Unit));

        internal static Point GuardHeading(Point look, Point other, Point guard, Point preferred)
            => other.Length > 0.01f ? Watch(look.Unit, other, guard, preferred, true) : guard.Unit;

        private static Point Watch(Point look, Point a, Point b, Point preferred, bool mustGuard)
        {
            Point target = a.Unit, threat = b.Unit;
            if (!mustGuard && Coverage(look, a, b) >= OpenView) return look;
            Point best = mustGuard ? threat : look;
            float score = float.NegativeInfinity;
            void Consider(Point heading)
            {
                if (heading.Length < 0.01f) return;
                heading = heading.Unit;
                float first = Point.Dot(heading, target), second = Point.Dot(heading, threat);
                if (mustGuard && second < 0.55f) return;
                float rank = 2.60f * Math.Min(first, second) + 0.32f * (first + second)
                    + 0.34f * Point.Dot(heading, look) + 0.29f * Point.Dot(heading, preferred);
                if (rank <= score) return;
                best = heading;
                score = rank;
            }
            Consider(look);
            Consider(target);
            Consider(threat);
            Consider(target + threat);
            Consider(target * 0.7f + threat);
            Consider(target + threat * 0.7f);
            Consider(preferred);
            Consider(new Point(-target.Y, target.X));
            Consider(new Point(target.Y, -target.X));
            if (mustGuard)
            {
                Point across = new Point(-threat.Y, threat.X);
                Consider(threat * 0.60f + across * 0.80f);
                Consider(threat * 0.60f - across * 0.80f);
            }
            return best;
        }
    }

    internal struct SpatialFootwork
    {
        private Point _destination;
        private float _until;
        private int _targetId, _threatId;

        internal bool Active { get; private set; }

        internal static bool CanTakeStep(LocalFootMap map, Point step, Point target, bool hasTarget,
            Point threat, bool hasThreat, float reach, int targetId = -1, Point guard = default, bool urgent = false)
        {
            Point at = map.Position + step;
            if (!map.CorridorFree(step) || !map.KeepsRearCovered(step, target, hasTarget, targetId,
                threat, hasThreat, guard, reach, urgent)) return false;
            Point a = target - map.Position, b = threat - map.Position;
            Point afterTarget = target - at, afterThreat = threat - at;
            if (hasTarget && afterTarget.Length < Math.Min(0.68f * reach, a.Length - 0.04f)) return false;
            if (hasTarget && afterTarget.Length < a.Length && afterTarget.Length <= 1.15f * reach
                && map.ReleaseExposure(at, targetId, target, reach) > Math.Max(0.24f,
                    map.ReleaseExposure(map.Position, targetId, target, reach) + 0.12f))
                return false;
            if (!hasThreat || b.Length > 2f * reach) return true;
            if (afterThreat.Length < Math.Min(0.85f * reach, b.Length - 0.04f)) return false;
            if (!hasTarget || a.Length > 1.5f * reach || a.Length < 0.01f || b.Length < 0.01f)
                return true;
            float spread = Point.Dot(a.Unit, b.Unit);
            float afterSpread = Point.Dot(afterTarget.Unit, afterThreat.Unit);
            Point look = map.Look.Unit;
            if (map.Look.Length > 0.01f
                && (FallsOutOfView(look, a, afterTarget) || FallsOutOfView(look, b, afterThreat))
                && afterSpread < spread + 0.12f)
                return false;
            // Do not enter a new pinch, or make an existing one materially worse.
            return afterSpread >= -0.25f || afterSpread >= spread - 0.1f;
        }

        private static bool FallsOutOfView(Point look, Point before, Point after)
            => Point.Dot(look, before.Unit) >= 0.35f && Point.Dot(look, after.Unit) < 0.17f;

        internal bool Choose(LocalFootMap map, float now, int targetId, int threatId,
            Point target, Point threat, Point lineSlot, bool hasLine, float reach,
            Point formationStep, Func<Point, bool> routeFree, out Point step, Point guard = default,
            bool rearPressure = false, bool urgent = false)
        {
            step = default;
            Point self = map.Position;
            Point formation = formationStep.Length > 0.9f ? formationStep.Unit * 0.9f : formationStep;
            float targetDistance = (target - self).Length;
            float exposure = map.ReleaseExposure(self, targetId, target, reach, out var exposedBy);
            bool unsafeAim = targetDistance <= reach * 1.15f && exposure > 0.24f;
            LocalFootMap.Occupant pushThreat = default;
            bool riskyPush = targetDistance <= 1.6f * reach && formation.Length > 0.1f
                && (target - self - formation).Length < targetDistance
                && map.ReleaseExposure(self + formation, targetId, target, reach, out pushThreat)
                    > Math.Max(0.24f, exposure + 0.12f);
            if ((threat - self).Length < 0.01f || (threat - self).Length > 2f * reach)
            {
                if (exposure > 0.24f)
                {
                    threat = exposedBy.Position;
                    threatId = exposedBy.Id;
                }
                else if (riskyPush)
                {
                    threat = pushThreat.Position;
                    threatId = pushThreat.Id;
                }
            }
            Point a = target - self, b = threat - self;
            bool pressured = a.Length >= 0.01f && b.Length >= 0.01f
                && (rearPressure || a.Length <= 1.5f * reach) && b.Length <= 2f * reach;
            float spread = pressured ? Point.Dot(a.Unit, b.Unit) : 1f;
            bool same = Active && targetId == _targetId && threatId == _threatId;
            bool crowded = a.Length >= 0.01f && a.Length < 0.68f * reach;
            bool crowdsTarget = a.Length >= 0.01f && a.Length <= 1.5f * reach && formation.Length > 0.1f
                && (a - formation).Length < Math.Min(0.68f * reach, a.Length - 0.04f);
            bool blindSide = pressured && spread < 0.15f && b.Length <= 1.4f * reach
                && map.Look.Length > 0.01f && Point.Dot(map.Look.Unit, b.Unit) < 0.17f;
            bool stepsIntoPinch = pressured && formation.Length > 0.1f && spread < 0.2f
                && Point.Dot((a - formation).Unit, (b - formation).Unit) < spread - 0.1f;
            bool pinch = pressured && (rearPressure || spread < -0.25f || blindSide || stepsIntoPinch);
            bool watchThreat = pressured || urgent;
            bool unsafeView = !map.KeepsRearCovered(formation, target, true, targetId, threat, watchThreat, guard, reach, urgent);
            if (!pinch && !unsafeAim && !riskyPush && !crowded && !crowdsTarget && !unsafeView
                && !(same && now < _until && a.Length <= reach))
            {
                this = default;
                return false;
            }

            if (same && now < _until && (_destination - self).Length <= 0.15f)
                return true;

            Point origin = self;
            float support = map.SupportDistance(origin);
            float nearest = pressured ? Math.Min(a.Length, b.Length) : a.Length;
            Point look = map.Look.Length > 0.01f ? map.Look.Unit : a.Unit;
            float leash = hasLine ? Math.Max(1.25f, Math.Min(2.1f, (origin - lineSlot).Length + 0.45f)) : 0f;
            float Score(Point delta)
            {
                Point at = origin + delta;
                Point toTarget = target - at, toThreat = threat - at;
                float clearance = pressured ? Math.Min(toTarget.Length, toThreat.Length) : toTarget.Length;
                if (clearance < Math.Min(0.75f, nearest - 0.06f)
                    || hasLine && (at - lineSlot).Length > leash) return float.NegativeInfinity;
                float releaseRisk = map.ReleaseExposure(at, targetId, target, reach);
                if (toTarget.Length < targetDistance - 0.04f && releaseRisk > Math.Max(0.24f, exposure + 0.12f))
                    return float.NegativeInfinity;
                float opening = pressured ? Point.Dot(toTarget.Unit, toThreat.Unit) : 0f;
                float progress = unsafeView ? 0.65f * Point.Dot(delta, formation.Unit) : 0f;
                float turn = 0f;
                if (pressured)
                {
                    Point postLook = ManagedGroupTactics.CombatFacing(look, toTarget, default, toThreat,
                        guard, false, true, urgent);
                    turn = 0.24f * (1f - Point.Dot(look, postLook))
                        + (FallsOutOfView(look, a, toTarget) ? 0.15f : 0f)
                        + (FallsOutOfView(look, b, toThreat) ? 0.15f : 0f);
                }
                float space = Math.Min(clearance, reach) - Math.Min(nearest, reach);
                return 1.8f * opening + 0.9f * space
                    + 0.45f * (support - map.SupportDistance(at))
                    - (hasLine ? 0.32f * (at - lineSlot).Length : 0f)
                    - 0.25f * Math.Max(0f, toTarget.Length - reach)
                    - 0.48f * releaseRisk
                    - 0.23f * delta.Length - turn + progress;
            }

            bool RouteSafe(Point delta) => map.CorridorFree(delta)
                && map.KeepsRearCovered(delta, target, true, targetId, threat, watchThreat, guard, reach, urgent)
                && routeFree(delta);

            float baseline = Score(default);
            if (float.IsNegativeInfinity(baseline))
                baseline = 1.8f * spread - 0.32f * (self - lineSlot).Length
                    - 0.25f * Math.Max(0f, a.Length - reach);
            Point latched = _destination - self;
            if (same && now < _until && Score(latched) >= baseline - 0.08f
                && RouteSafe(latched))
            {
                step = latched;
                return true;
            }

            Active = true;
            _targetId = targetId;
            _threatId = threatId;
            float best = baseline + 0.14f;
            Point axis = pressured ? (a.Unit - b.Unit).Unit : a.Unit;
            if (axis.Length < 0.01f) axis = formation.Unit;
            Point side = new Point(-axis.Y, axis.X);
            for (int i = 0; i < 8; i++)
            {
                float angle = i * (float)Math.PI / 4f;
                Point direction = side * (float)Math.Cos(angle) + axis * (float)Math.Sin(angle);
                for (int size = 0; size < (rearPressure ? 3 : 2); size++)
                {
                    Point candidate = direction * (size == 0 ? 0.9f : size == 1 ? 0.5f : 0.3f);
                    float score = Score(candidate);
                    if (score <= best || !RouteSafe(candidate)) continue;
                    best = score;
                    step = candidate;
                }
            }
            _destination = self + step;
            _until = now + (step.Length > 0.01f ? 0.48f : 0.12f);
            return true;
        }
    }
}
