using System;
using System.Numerics;
using CombatAI;
using Tactics = CombatAI.ManagedGroupTactics;
using Coordination = CombatAI.ManagedGroupCoordination;

namespace BattleBoard
{
    // Simulated stick response. The controller is shared; these gait and
    // acceleration approximations stand in for the Bannerlord engine.
    internal static class Locomotion
    {
        public const float StrafeFactor = 0.7f;
        public const float BackFactor = 0.5f;

        public static Vector2 DriveStick(Vector2 velocity, Tactics.Point stick, Vector2 heading, float dt)
        {
            float pace = stick.Length;
            Vector2 desired = Vector2.Zero;
            if (pace > 0.001f)
            {
                // ai150: ~2.8 m/s settled forward, with smaller strafe and backpedal pulses.
                float fore = stick.Y / pace;
                float gait = fore >= 0f ? MathF.Min(1f, 0.95f + 0.10f * fore) : 0.95f + 0.12f * fore;
                Vector2 right = new Vector2(heading.Y, -heading.X);
                desired = (heading * stick.Y + right * stick.X) * (2.8f * gait);
            }
            Vector2 change = desired - velocity;
            float distance = change.Length();
            float maxChange = (pace > 0.001f ? 15f : 19f) * dt;
            return distance <= maxChange ? desired : velocity + change * (maxChange / distance);
        }

        // Build a velocity from facing-axes input the way the engine reads it:
        // fwdInput/latInput in [-1,1], then per-axis speed factors.
        public static Vector2 FromAxesInput(Vector2 facing, float fwdInput, float latInput, float maxSpeed)
        {
            if (facing.LengthSquared() < 0.0001f) return Vector2.Zero;
            Vector2 f = Vector2.Normalize(facing);
            Vector2 left = new Vector2(-f.Y, f.X);
            Vector2 v = f * fwdInput + left * latInput;
            if (v.LengthSquared() > 1f) v = Vector2.Normalize(v);
            float fwd = Vector2.Dot(v, f);
            float lat = Vector2.Dot(v, left);
            Vector2 scaled = f * (fwd * (fwd >= 0f ? 1f : BackFactor)) + left * (lat * StrafeFactor);
            return scaled * maxSpeed;
        }
    }

    // Port of the mod's native-shaped group movement (CombatAiOverrideComponent
    // .GroupFight NativeMarchGoal) to the whiteboard. Same decision tree, same
    // thresholds, and geometry helpers (Tactics.Frame). The exchange model
    // provides the action cues for the shared footwork.
    internal static class Movement
    {
        private const float CloseGateX = 3.0f;       // x reach: far->close gate
        private const float LeadFar = 0.4f;          // intercept lead seconds
        private const float ChaseFar = 0.35f;        // chase weight far away
        private const float ChaseMax = 0.85f;        // chase weight cap at gate
        private const float BlendSpanX = 4.0f;       // x reach: blend span
        private const float CohesionRange = 6.0f;
        private const float DepthDead = 0.75f;
        private const float SpacingDist = 1.6f;
        private const float SpacingGain = 0.55f;
        private const float LineSpacing = 1.15f;
        private const float LineMaxWidth = 14f;
        private const float LineGain = 0.5f;
        private const float LinePushMax = 0.9f;

        internal static Tactics.Point Point(Vector2 v) => new Tactics.Point(v.X, v.Y);

        internal static void UpdateMap(World w, Fighter f)
        {
            f.Map.SetPose(Point(f.Pos), 0f, Point(f.Face), Point(f.MoveHeading));
            if (w.Now < f.NextMapScan) return;
            f.NextMapScan = w.Now + LocalFootMap.RefreshSeconds;
            f.Map.ClearOccupancy();
            foreach (Fighter other in w.Agents)
                if (other.Alive && other != f)
                    f.Map.Observe(other.Id, Point(other.Pos), 0f, other.Team != f.Team);
        }

        // Returns the facing-relative stick command for one agent this tick.
        public static Tactics.Point Drive(World w, Targeting targeting, Fighter f, out string phase)
        {
            f.PriorityMove = false;
            f.MoveGoalDistance = f.MoveProbeDistance = FootMovement.GroundProbeRange;
            f.PressurePlan = default;
            Fighter opponent = Facing.NearestOpponent(w, f);
            Fighter threat = Facing.Attention(w, f, opponent, out _, out var contact);
            if (!f.Combat.AimsSwing && opponent != null && threat != null && opponent != threat
                && f.PressureFootwork.Choose(f.Map, w.Now, opponent.Id, Point(opponent.Pos), Point(opponent.Vel),
                    contact, Fighter.Reach, delta => SpatialRouteFree(w, targeting, f, delta), out f.PressurePlan))
            {
                f.SpatialFootwork = default;
                var escape = f.PressurePlan.Step;
                f.MoveGoalDistance = escape.Length;
                var limit = FootMovement.LimitStep(escape.Unit * 0.84f, escape.Length, FootMovement.GroundProbeRange, Point(f.Vel));
                f.PriorityMove = limit.Length > 0.01f;
                phase = f.PriorityMove ? "pressure-exit" : "pressure-cover";
                return FootMovement.LocalInput(limit, f.Map.Heading);
            }
            Vector2 step = DriveCore(w, targeting, f, out phase);
            if (f.Combat.AimsSwing && w.ById(f.Combat.AttackTarget) is Fighter struck && struck.Alive)
            {
                Vector2 to = struck.Pos + struck.Vel * 0.2f - f.Pos;
                float distance = to.Length();
                if (distance > Fighter.Reach * 0.8f)
                {
                    phase = "swing-follow";
                    step = Avoid(w, f, to / distance, 1f, distance - Fighter.Reach * 0.8f + 0.4f);
                }
                else if (distance > 0.01f)
                    step -= to / distance * Math.Min(0f, Vector2.Dot(step, to / distance));
            }
            bool rear = threat != null && f.Committed >= 0 && opponent != null
                && Vector2.Dot(Vector2.Normalize(opponent.Pos - f.Pos), Vector2.Normalize(threat.Pos - f.Pos)) < -0.25f
                && (contact.Approaching || contact.Imminent);
            if (!f.Combat.AimsSwing && TrySpatialStep(w, targeting, f, step, threat, rear, contact.Releasing, out var exit))
            {
                float distance = exit.Length;
                f.MoveGoalDistance = distance;
                f.PriorityMove = distance > 0.08f;
                phase = f.PriorityMove ? "spatial-exit" : "spatial-hold";
                var wish = f.PriorityMove ? exit * (0.72f / distance) : default;
                var limited = FootMovement.LimitStep(wish, distance, FootMovement.GroundProbeRange, Point(f.Vel));
                if (limited.Length < 0.01f) f.PriorityMove = false;
                return FootMovement.LocalInput(limited, f.Map.Heading);
            }
            float speed = step.Length();
            if (speed < 0.01f) { f.PriorityMove = false; return default; }

            var requested = Point(step / speed);
            var direction = requested;
            if (FootMovement.FriendBlocks(f.Map.FriendlyAhead(direction), f.MoveProbeDistance))
            {
                Vector2 left = Rotate(step / speed, FootMovement.MarchSideAngle);
                Vector2 right = Rotate(step / speed, -FootMovement.MarchSideAngle);
                if (f.MarchSide == 0 || w.Now >= f.MarchSideUntil)
                    f.MarchSide = FootMovement.PickSide(f.Id,
                        FootMovement.SideRoom(FootMovement.GroundProbeRange, f.Map.FriendlyAhead(Point(left))),
                        FootMovement.SideRoom(FootMovement.GroundProbeRange, f.Map.FriendlyAhead(Point(right))));
                f.MarchSideUntil = w.Now + 0.7f;
                direction = Point(f.MarchSide == 1 ? left : right);
            }
            else
                f.MarchSide = 0;

            float probe = FootMovement.FightProbe(f.MoveProbeDistance);
            var clear = targeting.GroupOrders.TryGetOrder(f.Id, out _)
                ? targeting.GroupOrders.KeepClearOfFights(f.Id, f.Map.Position, direction, probe,
                    side => w.LineOfSight(f.Pos, f.Pos + new Vector2(side.X, side.Y) * probe), f.Map.BodyPositions)
                : direction;
            if ((clear - requested).Length > 0.01f)
            {
                if (phase == "formation-repair")
                {
                    phase = "yield-fight";
                    f.PriorityMove = false;
                    return default;
                }
                phase = clear.Length > 0.01f ? "around-fight" : "yield-fight";
            }
            Fighter target = w.ById(f.Committed);
            if (!f.Combat.AimsSwing && !SpatialFootwork.CanTakeStep(f.Map, clear * Math.Min(0.7f, f.MoveGoalDistance),
                target == null ? default : Point(target.Pos), target?.Alive == true,
                threat == null ? default : Point(threat.Pos), threat != null, Fighter.Reach, target?.Id ?? -1, urgent: contact.Releasing))
            {
                f.PriorityMove = false;
                phase = "spatial-hold";
                return default;
            }
            var allowed = FootMovement.LimitStep(clear * (speed / Fighter.MaxSpeed),
                f.MoveGoalDistance, FootMovement.GroundProbeRange, Point(f.Vel));
            if (allowed.Length < 0.01f) f.PriorityMove = false;
            return FootMovement.LocalInput(allowed, f.Map.Heading);
        }

        private static bool SpatialRouteFree(World w, Targeting targeting, Fighter f, Tactics.Point delta)
        {
            var at = f.Pos + new Vector2(delta.X, delta.Y);
            return World.InBounds(at) && w.LineOfSight(f.Pos, at)
                && (!targeting.GroupOrders.TryGetOrder(f.Id, out _) || targeting.GroupOrders.CanCross(f.Id, f.Map.Position, delta));
        }

        private static bool TrySpatialStep(World w, Targeting targeting, Fighter f, Vector2 formation,
            Fighter foe, bool rearPressure, bool urgent, out Tactics.Point step)
        {
            step = default;
            if (w.ById(f.Committed) is not Fighter victim || !victim.Alive)
            {
                f.SpatialFootwork = default;
                return false;
            }
            bool hasLine = targeting.GroupOrders.TryGetOrder(f.Id, out var order) && order.Station.Active;
            var threat = foe != null ? Point(foe.Pos) : hasLine && order.Station.Mode == ManagedBattleLine.Mode.Exposed
                ? order.Station.Threat : f.Map.Position;
            var stepWish = formation.LengthSquared() > 0.0001f
                ? Point(Vector2.Normalize(formation)) * f.MoveGoalDistance : default;
            return f.SpatialFootwork.Choose(f.Map, w.Now, victim.Id, foe?.Id ?? -1, Point(victim.Pos), threat,
                hasLine ? order.Station.Slot : default, hasLine, Fighter.Reach, stepWish,
                delta => SpatialRouteFree(w, targeting, f, delta), out step, rearPressure: rearPressure, urgent: urgent);
        }

        internal static bool KeepsGuardCovered(World w, Fighter f)
        {
            Vector2 guard = Facing.GuardBearing(w, f);
            if (guard.LengthSquared() < 0.0001f) return true;
            Vector2 heading = f.MoveHeading;
            var right = new Vector2(heading.Y, -heading.X);
            var direction = Point(heading * f.Stick.Y + right * f.Stick.X).Unit;
            var step = direction * Math.Min(0.7f, f.MoveGoalDistance);
            Fighter target = w.ById(f.Committed);
            return f.Map.KeepsRearCovered(step, target == null ? default : Point(target.Pos),
                target?.Alive == true, target?.Id ?? -1, Point(f.Pos + guard), true, Point(guard), Fighter.Reach);
        }

        private static Vector2 DriveCore(World w, Targeting targeting, Fighter f, out string phase)
        {
            phase = "idle";
            Fighter victim = f.Committed >= 0 ? w.ById(f.Committed) : null;
            bool coordinated = targeting.GroupOrders.TryGetOrder(f.Id, out var order);
            if (coordinated && order.Station.Active)
                return LineMove(w, f, victim != null && victim.Alive ? victim : null, order, out phase);
            if (coordinated && order.Stage != Coordination.Phase.Contact
                && (victim == null || !victim.Alive || (victim.Pos - f.Pos).Length() > Coordination.ContactRange(Fighter.Reach)))
                return FollowOrder(w, f, order, out phase);
            if (victim == null || !victim.Alive)
            {
                if (coordinated && (order.HasSecondary || (new Vector2(order.Goal.X, order.Goal.Y) - f.Pos).Length() > 0.18f))
                    return FollowOrder(w, f, order, out phase);
                return SupportMove(w, targeting, f, !coordinated, out phase);
            }

            Vector2 pos = f.Pos;
            float pd = (victim.Pos - pos).Length();
            float reach = Fighter.Reach;
            var self = new Tactics.Point(pos.X, pos.Y);
            var contact = new Tactics.Point(victim.Pos.X, victim.Pos.Y);
            if (coordinated && f.LineRelief.TryGoal(order, w.Now, victim.Id, self, contact, reach, out var relief))
            {
                f.Footwork = default;
                phase = "pull-back-line";
                var goal = new Vector2(relief.X, relief.Y);
                return DriveTo(w, f, goal - pos, 0.65f, 0.18f);
            }
            if (coordinated && pd > 0.01f && pd <= reach)
            {
                Vector2 aim = (victim.Pos - pos) / pd;
                bool releasing = victim.Combat.Phase == Exchange.Stage.Release;
                bool ready = victim.Combat.IsReady;
                bool opening = !ready && !releasing && ((victim.Combat.Releases > 0 && w.Now - victim.Combat.LastReleaseEnd <= 0.4f)
                    || Vector2.Dot(victim.Vel, aim) > 0.3f);
                bool readyThreat = ready && (f.ShakenUntil > w.Now || order.UnderPressure)
                    && Tactics.CanGuard(false, true, victim.Combat.AttackTarget == f.Id,
                    Vector2.Dot(f.Face, aim), Vector2.Dot(victim.Face, -aim), pd, reach);
                bool flank = victim.Committed != f.Id && Vector2.Dot(victim.Face, -aim) < 0.7f;
                bool canRepair = order.HasRepair && !ready && !releasing;
                if (canRepair)
                    foreach (Fighter threat in w.Agents)
                        if (threat != victim && threat.Alive && threat.Team != f.Team
                            && threat.Combat.IsAttacking && threat.Combat.AttackTarget == f.Id
                            && (threat.Pos - pos).Length() <= reach + 0.25f)
                        { canRepair = false; break; }
                if (f.ExchangeFootwork.TryGoal(order, w.Now, victim.Id, self, contact, reach,
                    !releasing, opening, readyThreat, flank, out var exchangeGoal, out var exchangeMove,
                    canRepair ? new Tactics.Point(f.Face.X, f.Face.Y) : default))
                {
                    f.Footwork = default;
                    Vector2 goal = new Vector2(exchangeGoal.X, exchangeGoal.Y);
                    phase = exchangeMove == Coordination.ExchangeMove.Repair ? "formation-repair"
                        : exchangeMove == Coordination.ExchangeMove.Press ? "exchange-press"
                        : exchangeMove == Coordination.ExchangeMove.GiveGround ? "exchange-give" : "exchange-outside";
                    f.PriorityMove = exchangeMove == Coordination.ExchangeMove.Repair || exchangeMove == Coordination.ExchangeMove.GiveGround;
                    return DriveTo(w, f, goal - pos, 0.5f);
                }
            }
            float closeGate = reach * CloseGateX;
            bool hasLine = targeting.Frontline.Frames.TryGetValue(f.Id, out Tactics.Frame line);
            // production IsImmediateThreat: close AND meaningfully engaged with
            // me (targeting me; no recent-hit channel exists on the whiteboard)
            bool immediate = pd <= Tactics.LocalMatchupRange(reach) && victim.Committed == f.Id;
            bool urgentMatchup = hasLine && line.Rejoining
                && (pd <= Tactics.LocalMatchupRange(reach) || (victim.Committed == f.Id && pd <= 15f));

            if (!coordinated && hasLine && !immediate && line.ShouldRecover(urgentMatchup))
                return RejoinMove(w, f, line, pos, out phase);

            bool detached = hasLine && line.Rejoining;
            if (detached) hasLine = false;

            if (pd > closeGate)
            {
                // FAR: chase blended with group forward; formation weight floor.
                Vector2 aim = victim.Pos + victim.Vel * LeadFar - pos;
                float ad = aim.Length();
                if (ad < 0.001f) { phase = "hold"; return Vector2.Zero; }
                Vector2 chase = aim / ad;
                Vector2 dir = chase;
                float speed = 1f;
                Vector2 fwd = Vector2.Zero;
                if (hasLine && line.Forward.Length > 0.01f)
                    fwd = new Vector2(line.Forward.X, line.Forward.Y);
                else if (!detached)
                    fwd = GroupForward(w, f);
                if (fwd.LengthSquared() > 0.25f)
                {
                    float t = Math.Clamp((pd - closeGate) / (reach * BlendSpanX), 0f, 1f);
                    float wChase = Math.Min(1f - t * (1f - ChaseFar), ChaseMax);
                    Vector2 blend = chase * wChase + fwd * (1f - wChase);
                    if (blend.LengthSquared() > 0.0001f) dir = Vector2.Normalize(blend);
                    if (hasLine && line.Contact)
                    {
                        var goal = line.Advance(new Tactics.Point(pos.X, pos.Y),
                            new Tactics.Point(chase.X, chase.Y), 2f);
                        Vector2 step = new Vector2(goal.X - pos.X, goal.Y - pos.Y);
                        phase = "close-front";
                        if (step.Length() > 0.2f)
                            return Avoid(w, f, Vector2.Normalize(step), 0.65f, step.Length());
                        return Vector2.Zero;
                    }
                    speed = Cohesion(w, targeting, f, fwd, hasLine ? line.Group : -1, out Vector2 lat);
                    if (lat.LengthSquared() > 0.0001f)
                    {
                        Vector2 mixed = dir + lat;
                        if (mixed.LengthSquared() > 0.0001f) dir = Vector2.Normalize(mixed);
                    }
                }
                phase = "advance";
                return Avoid(w, f, dir, speed, pd);
            }

            // CLOSE: step into reach, hold when aligned, repair real drift only.
            Tactics.Frame frame = hasLine ? line : default;
            Tactics.Point fight = coordinated ? f.Footwork.Goal(order, w.Now, victim.Id, self, contact, reach, false,
                f.ExchangeFootwork.IsSettlingRepair(victim.Id, w.Now))
                : frame.FightGoal(self, contact, reach, false);
            Vector2 stepToFight = new Vector2(fight.X - pos.X, fight.Y - pos.Y);
            float move = stepToFight.Length();
            phase = move <= 0.18f ? "hold-line" : pd > reach ? "close" : "align";
            if (move <= 0.18f) return Vector2.Zero;
            float mag = coordinated && pd <= reach ? Math.Clamp(move / 0.75f, 0.3f, 0.6f)
                : move < 0.9f ? 0.6f : 0.85f;
            return Avoid(w, f, stepToFight / move, mag, move + 0.35f, move);
        }

        // Fight from the slot in the line; short exchange steps stay close to it.
        private static Vector2 LineMove(World w, Fighter f, Fighter victim, Coordination.Order order, out string phase)
        {
            var station = order.Station;
            var self = new Tactics.Point(f.Pos.X, f.Pos.Y);
            var contact = victim != null ? new Tactics.Point(victim.Pos.X, victim.Pos.Y) : default;
            float reach = Fighter.Reach;
            Vector2 step = f.LineKeeper.Step(station, w.Now, f.Id, self, contact, victim != null, reach,
                out float pace, out phase, f.Combat.IsAttacking) is var s ? new Vector2(s.X, s.Y) : default;
            float pd = victim != null ? (victim.Pos - f.Pos).Length() : float.MaxValue;
            f.PriorityMove = step.LengthSquared() > 0.42f * 0.42f
                || station.Mode == CombatAI.ManagedBattleLine.Mode.Exposed
                || station.Mode == CombatAI.ManagedBattleLine.Mode.Backing && step.LengthSquared() > 0.01f;
            if (!f.PriorityMove && phase != "keep-up" && phase != "ease-back"
                && victim != null && pd > 0.01f && pd <= reach
                && station.Mode != CombatAI.ManagedBattleLine.Mode.Backing
                && station.Mode != CombatAI.ManagedBattleLine.Mode.Exposed)
            {
                Vector2 aim = (victim.Pos - f.Pos) / pd;
                bool releasing = victim.Combat.Phase == Exchange.Stage.Release;
                bool ready = victim.Combat.IsReady;
                bool opening = !ready && !releasing && ((victim.Combat.Releases > 0 && w.Now - victim.Combat.LastReleaseEnd <= 0.4f)
                    || Vector2.Dot(victim.Vel, aim) > 0.3f);
                bool readyThreat = ready && (f.ShakenUntil > w.Now || order.UnderPressure)
                    && Tactics.CanGuard(false, true, victim.Combat.AttackTarget == f.Id,
                    Vector2.Dot(f.Face, aim), Vector2.Dot(victim.Face, -aim), pd, reach);
                bool flank = victim.Committed != f.Id && Vector2.Dot(victim.Face, -aim) < 0.7f;
                if (f.ExchangeFootwork.TryGoal(order, w.Now, victim.Id, self, contact, reach,
                    !releasing, opening, readyThreat, flank, out var goal, out var move)
                    && (goal - station.FightPoint(self, contact, reach, reach * 0.8f)).Length <= 0.9f)
                {
                    Vector2 to = new Vector2(goal.X, goal.Y) - f.Pos;
                    phase = move == Coordination.ExchangeMove.Press ? "exchange-press"
                        : move == Coordination.ExchangeMove.GiveGround ? "exchange-give" : "exchange-outside";
                    f.PriorityMove = move == Coordination.ExchangeMove.GiveGround;
                    return DriveTo(w, f, to, 0.5f);
                }
            }
            float distance = step.Length();
            return distance > 0.01f ? Avoid(w, f, step / distance, pace, distance) : Vector2.Zero;
        }

        private static Vector2 DriveTo(World w, Fighter f, Vector2 step, float pace, float minDistance = 0.01f)
        {
            float distance = step.Length();
            return distance > minDistance ? Avoid(w, f, step / distance, pace, distance) : Vector2.Zero;
        }

        private static Vector2 FollowOrder(World w, Fighter f, Coordination.Order order, out string phase)
        {
            phase = order.Stage == Coordination.Phase.Assemble ? "assemble"
                : order.Stage == Coordination.Phase.Rejoin ? "rejoin-group"
                : order.Stage == Coordination.Phase.Contact ? "front-contact" : "advance-group";
            Vector2 step = new Vector2(order.Goal.X, order.Goal.Y) - f.Pos;
            float distance = step.Length();
            return distance > 0.18f ? Avoid(w, f, step / distance, order.Pace, distance) : Vector2.Zero;
        }

        private static Vector2 RejoinMove(World w, Fighter f, Tactics.Frame line, Vector2 pos, out string phase)
        {
            phase = "rejoin";
            var goal = line.RecoveryGoal;
            Vector2 to = new Vector2(goal.X - pos.X, goal.Y - pos.Y);
            float d = to.Length();
            if (d < Tactics.RecoveryStop) return Vector2.Zero;
            float speed = d > 2.5f ? 0.9f : 0.6f;
            return Avoid(w, f, Vector2.Normalize(to), speed, d);
        }

        // No commitment: support ~1.6 m behind a nearby teammate facing the
        // enemy mass; rejoin when separated; hold when truly alone.
        private static Vector2 SupportMove(World w, Targeting targeting, Fighter f, bool allowRejoin, out string phase)
        {
            phase = "support";
            Fighter nearestAlly = null, fightingAlly = null;
            float best = float.MaxValue, bestF = float.MaxValue;
            Vector2 enemySum = Vector2.Zero;
            int enemies = 0;
            foreach (Fighter a in w.Agents)
            {
                if (!a.Alive || a.Id == f.Id) continue;
                if (a.Team == f.Team)
                {
                    float d = (a.Pos - f.Pos).Length();
                    if (d < best) { best = d; nearestAlly = a; }
                    if (a.Committed >= 0 && w.ById(a.Committed) is Fighter op && op.Alive && d < bestF)
                    { bestF = d; fightingAlly = a; }
                }
                else { enemySum += a.Pos; enemies++; }
            }
            bool hasLine = targeting.Frontline.Frames.TryGetValue(f.Id, out Tactics.Frame line);
            if (allowRejoin && hasLine && line.ShouldRecover(false))
                return RejoinMove(w, f, line, f.Pos, out phase);
            if (nearestAlly == null || enemies == 0) { phase = "hold"; return Vector2.Zero; }
            // mirror of the mod: support the fighter, not the huddle -- layer
            // behind a teammate who is actually fighting when one exists.
            Vector2 behind;
            if (fightingAlly != null && w.ById(fightingAlly.Committed) is Fighter opponent && opponent.Alive)
            {
                Vector2 fwd = opponent.Pos - fightingAlly.Pos;
                behind = fwd.LengthSquared() > 0.001f ? -Vector2.Normalize(fwd) : Vector2.Zero;
                nearestAlly = fightingAlly;
            }
            else
            {
                Vector2 enemyCentre = enemySum / enemies;
                behind = Vector2.Normalize(nearestAlly.Pos - enemyCentre);
            }
            Vector2 goal = nearestAlly.Pos + behind * 1.6f;
            Vector2 to = goal - f.Pos;
            float dist = to.Length();
            if (dist < 0.3f) return Vector2.Zero;
            return Avoid(w, f, to / dist, dist > 2.5f ? 0.85f : 0.55f, dist);
        }

        private static Vector2 GroupForward(World w, Fighter f)
        {
            Vector2 allySum = Vector2.Zero, enemySum = Vector2.Zero;
            int na = 0, ne = 0;
            foreach (Fighter a in w.Agents)
            {
                if (!a.Alive) continue;
                if (a.Team == f.Team) { allySum += a.Pos; na++; }
                else { enemySum += a.Pos; ne++; }
            }
            if (na == 0 || ne == 0) return Vector2.Zero;
            Vector2 fwd = enemySum / ne - allySum / na;
            return fwd.LengthSquared() > 0.001f ? Vector2.Normalize(fwd) : Vector2.Zero;
        }

        // Slow leaders, never pull anyone backward; lateral spread into a soft
        // order-preserving line; gentle spacing push from crowding neighbours.
        private static float Cohesion(World w, Targeting targeting, Fighter f, Vector2 fwd, int group, out Vector2 lateralPush)
        {
            lateralPush = Vector2.Zero;
            float speedScale = 1f;
            Vector2 lat = new Vector2(-fwd.Y, fwd.X);
            Vector2 sum = Vector2.Zero;
            int teamN = 0;
            var buf = new System.Collections.Generic.List<(float s, int id)>();
            bool InGroup(Fighter a) => a.Alive && a.Team == f.Team
                && (group < 0 || (targeting.Frontline.Frames.TryGetValue(a.Id, out var other) && other.Group == group));
            foreach (Fighter a in w.Agents)
                if (InGroup(a)) { sum += a.Pos; teamN++; }
            if (teamN == 0) return 1f;
            Vector2 centre = sum / teamN;
            foreach (Fighter a in w.Agents)
                if (InGroup(a))
                    buf.Add((Vector2.Dot(a.Pos - centre, lat), a.Id));
            buf.Sort((x, y) => x.s != y.s ? x.s.CompareTo(y.s) : x.id.CompareTo(y.id));
            int rank = 0;
            float myS = 0f;
            for (int i = 0; i < buf.Count; i++)
                if (buf[i].id == f.Id) { rank = i; myS = buf[i].s; break; }

            float depthSum = 0f, latPush = 0f;
            int n = 0;
            foreach (Fighter a in w.Agents)
            {
                if (a.Id == f.Id || !InGroup(a)) continue;
                Vector2 d = a.Pos - f.Pos;
                float dist = d.Length();
                if (dist > CohesionRange || dist < 0.01f) continue;
                depthSum += Vector2.Dot(d, fwd);
                n++;
                if (dist < SpacingDist)
                {
                    float latD = Vector2.Dot(d, lat);
                    latPush -= (latD >= 0f ? 1f : -1f) * (1f - dist / SpacingDist);
                }
            }
            if (n > 0 && depthSum / n < -DepthDead) speedScale = 0.65f;
            float spacing = Math.Min(LineSpacing, LineMaxWidth / Math.Max(1, teamN - 1));
            float sDes = (rank - (teamN - 1) * 0.5f) * spacing;
            float linePush = Math.Clamp((sDes - myS) * LineGain, -LinePushMax, LinePushMax);
            if (Math.Abs(latPush) > 0.001f)
                linePush += Math.Clamp(latPush * SpacingGain, -SpacingGain, SpacingGain);
            if (Math.Abs(linePush) > 0.001f)
                lateralPush = lat * linePush;
            return speedScale;
        }

        // Obstacle/wall avoidance. Agents themselves are separation physics,
        // not steering. For walls: small rotations first (native-flavoured
        // side-stepping); if both are blocked -- typically a corner or a wide
        // face -- detour around the nearest corner of the blocking obstacle,
        // the same corner the path estimate uses.
        // Sticky corner detours: once an agent commits to rounding a corner it
        // keeps that waypoint until reached (or the direct path opens), so it
        // cannot oscillate between "aim at goal" and "side-step" every tick.
        private static Vector2 Avoid(World w, Fighter f, Vector2 dir, float mag, float dist, float destinationDistance = 0f)
        {
            f.MoveGoalDistance = destinationDistance > 0f ? destinationDistance : dist;
            f.MoveProbeDistance = dist;
            if (w.Obstacles.Count == 0) return dir * (mag * Fighter.MaxSpeed);
            float probe = Math.Min(dist, 1.2f);
            bool directClear = w.LineOfSight(f.Pos, f.Pos + dir * probe);

            if (f.Detour is Vector2 sticky)
            {
                bool reached = (sticky - f.Pos).Length() < 0.7f;
                if (reached || (directClear && Vector2.Dot(Vector2.Normalize(sticky - f.Pos), dir) < 0.3f))
                    f.Detour = null;
                else
                {
                    Vector2 toSticky = sticky - f.Pos;
                    if (toSticky.LengthSquared() > 0.001f)
                    {
                        f.MoveGoalDistance = toSticky.Length();
                        return Vector2.Normalize(toSticky) * (mag * Fighter.MaxSpeed);
                    }
                    f.Detour = null;
                }
            }

            if (directClear)
                return dir * (mag * Fighter.MaxSpeed);
            for (int i = 0; i < 2; i++)
            {
                float sign = i == 0 ? 1f : -1f;
                Vector2 rot = Rotate(dir, sign * 0.8f);
                if (w.LineOfSight(f.Pos, f.Pos + rot * probe))
                    return rot * (mag * Fighter.MaxSpeed);
            }
            // corner detour: pick the obstacle corner that shortens the path
            Obstacle hit = default;
            bool found = false;
            foreach (Obstacle o in w.Obstacles)
                if (World.SegmentHitsRect(f.Pos, f.Pos + dir * (probe + 0.5f), o)) { hit = o; found = true; break; }
            if (found)
            {
                Vector2 best = Vector2.Zero;
                float bestScore = float.MaxValue;
                for (int corner = 0; corner < 4; corner++)
                {
                    Vector2 c = new Vector2(corner % 2 == 0 ? hit.Left - 0.5f : hit.Right + 0.5f,
                                            corner / 2 == 0 ? hit.Bottom - 0.5f : hit.Top + 0.5f);
                    if (!World.InBounds(c)) continue;
                    if (!w.LineOfSight(f.Pos, c)) continue;
                    float score = (c - f.Pos).Length() + (c - (f.Pos + dir * dist)).Length() * 0.6f;
                    if (score < bestScore) { bestScore = score; best = c; }
                }
                if (bestScore < float.MaxValue)
                {
                    Vector2 to = best - f.Pos;
                    if (to.LengthSquared() > 0.001f)
                    {
                        f.Detour = best;
                        f.MoveGoalDistance = to.Length();
                        return Vector2.Normalize(to) * (mag * Fighter.MaxSpeed);
                    }
                }
            }
            // last resort: slide along whichever rotation is less blocked
            for (int i = 0; i < 2; i++)
            {
                float sign = i == 0 ? 1f : -1f;
                Vector2 rot = Rotate(dir, sign * 1.5f);
                if (w.LineOfSight(f.Pos, f.Pos + rot * probe * 0.6f))
                    return rot * (mag * Fighter.MaxSpeed * 0.7f);
            }
            return Vector2.Zero;
        }

        private static Vector2 Rotate(Vector2 v, float rad)
        {
            float c = MathF.Cos(rad), s = MathF.Sin(rad);
            return new Vector2(v.X * c - v.Y * s, v.X * s + v.Y * c);
        }
    }
}
