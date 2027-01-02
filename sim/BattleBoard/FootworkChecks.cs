using System;
using System.Numerics;
using CombatAI;
using Point = CombatAI.ManagedGroupTactics.Point;

namespace BattleBoard
{
    internal static class FootworkChecks
    {
        internal static int Run()
        {
            var east = new Point(1f, 0f);
            var north = new Point(0f, 1f);
            Check(FootMovement.LocalInput(east, east), new Point(0f, 1f), "ahead should use forward");
            Check(FootMovement.LocalInput(east, north), new Point(1f, 0f), "turning should change forward into right strafe");
            Check(FootMovement.LocalInput(east, east * -1f), new Point(0f, -1f), "same step behind the fighter should backpedal");
            Check(FootMovement.LocalInput((east + north).Unit, north),
                new Point(0.7071f, 0.7071f), "diagonal should keep its strength");
            Check(FootMovement.LocalInput(east, default), default, "no heading should not invent a forward axis");

            Check(FootMovement.LimitStep(east, 2f, 1.5f, default), east, "open ground should preserve the wish");
            Check(FootMovement.LimitStep(east, 0.24f, 1.5f, default).Length < 0.5f, "short goal should taper");
            Check(FootMovement.LimitStep(east, 0.24f, 1.5f, east * 3.1f), default,
                "fast approach should coast rather than drive past the goal");
            Check(FootMovement.LimitStep(east, 2f, 0.1f, default), default, "blocked ground should not move");
            Check(FootMovement.LimitStep(east, 2f, float.NaN, default), default, "unknown ground should not move");
            Check(FootMovement.StraightClearance(east, new Point(0.5f, 0.45f), 1.5f) == 0f,
                "a probe that slides sideways should not report forward clearance");
            Check(FootMovement.StraightClearance(east, east * 0.6f, 1.5f) > 0.59f,
                "a stopped straight probe should report available ground");
            CheckBattleMap();
            CheckSpatialDecisions();
            CheckBoundFacing();
            CheckLivePinch();
            CheckEarlyPressure();
            CheckLiveTracking();
            CheckSwingTracking();
            CheckLoadedFreedom();
            Console.WriteLine("Footwork checks passed: live tracking and swing follow-through, early flank awareness, joint escape and facing, and safe blocked exits.");
            return 0;
        }

        private static void CheckSwingTracking()
        {
            foreach (Exchange.Stage stage in new[] { Exchange.Stage.Release })
            {
                var world = new World();
                var targeting = new Targeting();
                var actor = new Fighter(1, 1, 10f, 10f) { Committed = 2 };
                var opponent = new Fighter(2, 2, 11.7f, 10.2f) { IsPlayer = true };
                actor.Combat.Phase = stage;
                actor.Combat.AttackTarget = opponent.Id;
                world.Agents.AddRange(new[] { actor, opponent });
                Movement.UpdateMap(world, actor);
                var stick = Movement.Drive(world, targeting, actor, out string phase);
                Check(phase == "swing-follow" && stick.Y > 0.3f && actor.Committed == opponent.Id,
                    $"{stage} planted the feet instead of following the current swing target");
                Check(Vector2.Dot(Vector2.Normalize(Facing.Desired(world, targeting, actor)),
                    Vector2.Normalize(opponent.Pos - actor.Pos)) > 0.999f,
                    $"{stage} stopped aiming at the actual swing target");
            }
        }

        private static void CheckLoadedFreedom()
        {
            foreach (Exchange.Stage stage in new[] { Exchange.Stage.Ready, Exchange.Stage.Hold, Exchange.Stage.Feint, Exchange.Stage.Aim })
            {
                var world = new World();
                var targeting = new Targeting();
                var actor = new Fighter(1, 1, 10f, 10f) { Committed = 2 };
                var opponent = new Fighter(2, 2, 12f, 10f) { IsPlayer = true };
                var threat = new Fighter(3, 2, 10f, 11.4f) { Committed = actor.Id, Face = -Vector2.UnitY };
                threat.Combat.Phase = Exchange.Stage.Ready;
                threat.Combat.AttackTarget = actor.Id;
                actor.Combat.AttackTarget = opponent.Id;
                world.Agents.AddRange(new[] { actor, opponent, threat });
                Movement.UpdateMap(world, actor);
                Vector2 freeFacing = Facing.Desired(world, targeting, actor);
                actor.Combat.Phase = stage;
                Check(!actor.Combat.AimsSwing && Vector2.Distance(Facing.Desired(world, targeting, actor), freeFacing) < 0.001f,
                    $"{stage} replaced free attention with release-only aim");
                Movement.Drive(world, targeting, actor, out string phase);
                Check(phase != "swing-follow", $"{stage} used release-only movement while still loaded");
            }
        }

        private static void CheckBoundFacing()
        {
            var east = new Point(1f, 0f);
            var north = new Point(0f, 1f);
            const float reach = 1.55f;
            var map = new LocalFootMap();
            map.SetPose(default, 0f, east, east);

            var target = east * 2.9f;
            map.Observe(2, target, 0f, true);
            Check(SpatialFootwork.CanTakeStep(map, east * 0.65f, target, true, default, false, reach, 2),
                "clear approach without a guard was rejected");
            Check(!SpatialFootwork.CanTakeStep(map, east * 0.65f, target, true, default, false, reach, 2, east * -1f),
                "approached the primary while guard requires looking away from it");

            map.ClearOccupancy();
            map.Observe(3, north * 0.45f - east * 0.65f, 0f, true);
            map.Observe(4, east * -1f, 0f, true);
            Check(!map.KeepsRearCovered(north * 0.9f, default, false, -1, default, false, default, reach),
                "an existing rear threat masked increasing exposure to a different enemy halfway through");
            map.ClearOccupancy();
            map.Observe(3, north * 0.45f - east * 0.65f, 0f, true);
            Check(map.KeepsRearCovered(north * -0.8f, default, false, -1, default, false, default, reach),
                "existing rear exposure prevented moving to reduce it");
            map.ClearOccupancy();
            map.Observe(3, east * -1.9f + north * 1.4f, 0f, true);
            Check(!map.KeepsRearCovered(east * -0.4f + north * 0.3f, default, false, -1, default, false, default, reach),
                "moved deeper into an existing blind spot without a target");

            map.ClearOccupancy();
            map.SetPose(default, 0f, (east + north).Unit, east);
            target = east * 1.45f;
            map.Observe(2, target, 0f, true);
            map.Observe(3, east * 0.1f + north * 1.55f, 0f, true);
            Check(!map.KeepsRearCovered(east * 0.6f, target, true, 2, default, false, default, reach),
                "a threat stayed in the free view but was exposed by turning to the committed target");
        }

        private static void CheckLivePinch()
        {
            var world = new World();
            var targeting = new Targeting();
            var actor = new Fighter(1, 1, 10f, 10f) { Committed = 2 };
            var front = new Fighter(2, 2, 11.25f, 10f) { Committed = 1 };
            // ai153: a ready attacker roughly 107 degrees off the committed target.
            var rear = new Fighter(3, 2, 9.50f, 8.37f) { Committed = 1, IsPlayer = true };
            rear.Face = Vector2.Normalize(actor.Pos - rear.Pos);
            rear.Combat.Phase = Exchange.Stage.Ready;
            rear.Combat.AttackTarget = actor.Id;
            var ally = new Fighter(4, 1, 11f, 11.7f);
            world.Agents.AddRange(new[] { actor, front, rear, ally });
            targeting.MaybeRunPass(world);
            Check(targeting.GroupOrders.TryGetOrder(actor.Id, out var order) && order.Station.Active,
                "the live pinch fixture needs an actual formation order to override");
            actor.Committed = front.Id;
            Movement.UpdateMap(world, actor);
            var stick = Movement.Drive(world, targeting, actor, out string phase);
            Vector2 look = Facing.Desired(world, targeting, actor);
            Check(phase == "pressure-exit" && stick.Length > 0.25f && actor.Committed == front.Id,
                "the live movement path did not leave the line to make room without retargeting");
            Check(Vector2.Dot(look, Vector2.UnitX) > 0.25f && Vector2.Dot(look, -rear.Face) > 0.25f,
                "the live look path faced one threat at the expense of the other");

            var offset = Movement.Point(rear.Pos - actor.Pos);
            var pressure = GroupPressureContact.Read(rear.Id, offset, Movement.Point(rear.Pos), default,
                Movement.Point(rear.Face), actor.Map.Look, offset.Unit.X, Fighter.Reach, Fighter.Reach, true, true, true, false, true);
            var blocked = new PressureFootwork();
            Check(blocked.Choose(actor.Map, world.Now, front.Id, Movement.Point(front.Pos), default,
                pressure, Fighter.Reach, _ => false, out var hold)
                && hold.Step.Length < 0.01f && hold.Look.X > 0.25f && Point.Dot(hold.Look, offset.Unit) > 0.25f,
                "when all exits were blocked the fighter should still keep a viable view of both enemies");

            rear.Combat.Phase = Exchange.Stage.Release;
            Movement.Drive(world, targeting, actor, out _);
            Check(Vector2.Dot(Facing.Desired(world, targeting, actor), -rear.Face) >= 0.55f,
                "normal steering path ignored an imminent rear strike");
        }

        private static void CheckEarlyPressure()
        {
            var world = new World();
            var targeting = new Targeting();
            var actor = new Fighter(1, 1, 10f, 10f) { Committed = 2 };
            var front = new Fighter(2, 2, 11.4f, 10f) { Committed = 1 };
            var player = new Fighter(3, 2, 5.1f, 10f) { IsPlayer = true, Face = Vector2.UnitX };
            world.Agents.AddRange(new[] { actor, front, player });
            Movement.UpdateMap(world, actor);
            Check(actor.Map.Occupants.Count == 2 && actor.Map.BodyPositions.Count == 1,
                "awareness should extend farther than the body collision map");
            Movement.Drive(world, targeting, actor, out string phase);
            Check(!phase.StartsWith("pressure-", StringComparison.Ordinal), "an idle distant player caused a premature escape");
            player.Vel = new Vector2(3.3f, 0f);
            var stick = Movement.Drive(world, targeting, actor, out phase);
            Check(phase == "pressure-exit" && stick.Length > 0.25f && actor.Committed == front.Id,
                "a closing player did not trigger a reposition before reaching the old local range");
        }

        private static void CheckLiveTracking()
        {
            var world = new World();
            var targeting = new Targeting();
            var actor = new Fighter(1, 1, 10f, 10f) { Committed = 2, Face = Vector2.UnitX };
            var opponent = new Fighter(2, 2, 11.5f, 10f) { IsPlayer = true };
            world.Agents.AddRange(new[] { actor, opponent });
            Movement.UpdateMap(world, actor);
            opponent.Pos += new Vector2(0f, 1f);
            Check(Vector2.Dot(Facing.Desired(world, targeting, actor), Vector2.Normalize(opponent.Pos - actor.Pos)) > 0.999f,
                "an uncontested opponent moved inside the old look cone without being tracked");
            opponent.Pos = actor.Pos - Vector2.UnitX * 1.5f;
            Check(Vector2.Dot(Facing.Desired(world, targeting, actor), -Vector2.UnitX) > 0.999f,
                "steering did not follow the same opponent when it crossed behind");
        }

        private static void CheckSpatialDecisions()
        {
            var east = new Point(1f, 0f);
            var north = new Point(0f, 1f);
            var map = new LocalFootMap();
            var footwork = new SpatialFootwork();
            map.SetPose(default, 0f, east, east);
            map.Observe(2, east * 1.25f, 0f, true);
            map.Observe(3, east * -1.25f, 0f, true);
            map.Observe(4, north * 1.7f, 0f, false);
            bool Plan(float time, Func<Point, bool> route, out Point step) => footwork.Choose(map, time,
                2, 3, east * 1.25f, east * -1.25f, default, true, 1.55f, default, route, out step);
            Check(Plan(0f, _ => true, out var exit) && exit.Y > 0.5f && Math.Abs(exit.X) < 0.1f,
                "pinched fighter did not take the supported exit");
            map.SetPose(exit * 0.35f, 0f, east, east);
            Check(Plan(0.15f, _ => true, out var continued) && continued.Y > 0f,
                "fighter flipped sides midway through a valid escape");
            map.SetPose(default, 0f, east, east);
            footwork = default;
            Check(Plan(0.5f, p => p.Y < 0f, out var alternate) && alternate.Y < -0.5f,
                "exit did not respect blocked terrain in the preferred direction");
            footwork = default;
            Check(Plan(0.6f, _ => false, out var wait) && wait.Length == 0f,
                "pinched fighter tried to run through a blocked exit");
            footwork = default;
            Check(footwork.Choose(map, 0.7f, 2, 3, east * 1.25f, east * -1.25f, default, true, 1.55f,
                default, s => s.Length <= 0.31f, out var shortExit, rearPressure: true, urgent: true)
                && shortExit.Y > 0.25f && shortExit.Length <= 0.31f,
                "rear response did not consider a shorter safe exit when regular steps were blocked");
            map.ClearOccupancy();
            map.Observe(2, east * 0.8f, 0f, true);
            footwork = default;
            Check(footwork.Choose(map, 1f, 2, -1, east * 0.8f, default, default, true, 1.55f,
                default, _ => true, out var createRoom) && createRoom.X < -0.3f,
                "crowded fighter did not back out toward useful weapon distance");

            var sideTarget = east * 1.4f;
            var sideThreat = north * 1.5f;
            map.ClearOccupancy();
            map.Observe(2, sideTarget, 0f, true);
            map.Observe(3, sideThreat, 0f, true);
            map.SetPose(default, 0f, (east + north).Unit, east);
            footwork = default;
            Check(!footwork.Choose(map, 1.1f, 2, 3, sideTarget, sideThreat, default, true, 1.55f,
                default, _ => true, out _), "visible side threat caused unnecessary repositioning");
            Check(!SpatialFootwork.CanTakeStep(map, north * 0.6f, sideTarget, true, sideThreat, true, 1.55f),
                "press was allowed to close into the side threat's strike range");
            Check(SpatialFootwork.CanTakeStep(map, east * 0.1f, sideTarget, true, sideThreat, true, 1.55f),
                "a clear short press that keeps reach and view was rejected");
            map.ClearOccupancy();
            var swingTarget = east * 2f;
            map.Observe(2, swingTarget, 0f, true);
            map.Observe(3, north * 1.6f + east * 0.5f, 0f, true);
            Check(map.ReleaseExposure(default, 2, swingTarget, 1.55f) == 0f,
                "the current swing bearing should not have rear exposure");
            Check(!SpatialFootwork.CanTakeStep(map, east * 0.85f, swingTarget, true, default, false, 1.55f, 2),
                "push exposed the fighter on exact release aim to an enemy outside its attention slot");
        }

        private static void CheckBattleMap()
        {
            var world = new World();
            var targeting = new Targeting();
            var phases = new string[4];
            var a = new Fighter(1, 1, 10.1f, 10.1f);
            var b = new Fighter(2, 2, 13f, 10.1f);
            var c = new Fighter(3, 1, 10.1f, 11f);
            world.Agents.AddRange(new[] { a, b, c });
            Program.StepWorld(world, targeting, null, 1f / 60f, phases);
            Check(a.Map.Occupants.Count == 2 && b.Map.Occupants.Count == 2,
                "normal sim tick did not map nearby fighters for each agent");
            Check(a.Map.Occupants[0].Hostile && !a.Map.Occupants[1].Hostile && b.Map.Occupants[0].Hostile,
                "hostility must be relative to the observing fighter");
            Check(a.Map.FriendlyAhead(new Point(0f, 1f)) > 0f && a.Map.FriendlyAhead(new Point(1f, 0f)) < 0f,
                "the front cone should find a nearby friendly but not treat a hostile as a friendly body");
            var cell = LocalFootMap.CellAt(a.Map.Position);
            a.Face = -Vector2.UnitX;
            Movement.UpdateMap(world, a);
            Check(LocalFootMap.CellAt(a.Map.Position) == cell && a.Map.Look.X < 0f && a.Map.Heading.X > 0f,
                "turning the look vector rotated or moved the fighter's grid");
            b.Alive = false;
            world.Now += LocalFootMap.RefreshSeconds;
            Movement.UpdateMap(world, a);
            Check(a.Map.Occupants.Count == 1 && a.Map.Occupants[0].Id == c.Id,
                "occupancy refresh did not drop a removed fighter");

            world.Agents.Clear();
            world.Now = 0f;
            targeting.Reset();
            a = new Fighter(1, 1, 8f, 12f);
            b = new Fighter(2, 2, 18f, 12f);
            world.Agents.AddRange(new[] { a, b });
            for (int i = 0; i < 60; i++)
                Program.StepWorld(world, targeting, null, 1f / 60f, phases);
            Check(a.Pos.X > 8.5f && b.Pos.X < 17.5f,
                "normal sim ticks did not execute shared footwork toward the fight");
        }

        private static void Check(Point actual, Point expected, string message)
            => Check((actual - expected).Length < 0.001f, message);

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
    }
}
