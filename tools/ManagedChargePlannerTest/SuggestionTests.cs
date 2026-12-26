using System;
using System.Collections.Generic;
using System.Linq;
using CombatAI;
using C = CombatAI.ManagedChargeTargetPlanner.Candidate;
using F = CombatAI.ManagedChargeTargetPlanner.Fighter;
using Commit = CombatAI.ManagedSuggestCommit;
using Tactics = CombatAI.ManagedGroupTactics;
using Groups = CombatAI.ManagedGroupCoordination;

internal static class SuggestionTests
{
    private static int _passed;
    private static readonly Dictionary<int, int> NoExternal = new Dictionary<int, int>();
    private static readonly Dictionary<int, float> NoPressure = new Dictionary<int, float>();
    private static readonly HashSet<int> NoLone = new HashSet<int>();
    private static C Option(int id, float distance = 5f, float grade = 1f, bool incoming = false, int ally = -1)
        => new C(id, grade, distance, 1f, incoming, pressuredAlly: ally);
    private static F Fighter(int id, int current, params C[] options)
        => new F { Id = id, Current = current, Options = options };
    private static int[] Plan(float time, params F[] fighters)
        => Commit.Commit(fighters, NoExternal, NoPressure, NoLone, time, null, null);
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
    private static void Test(string name, Action run)
    {
        Commit.Reset();
        run();
        _passed++;
        Console.WriteLine("PASS " + name);
    }

    internal static int Run()
    {
        Test("player support fills an idle melee slot without taking other matchups", () =>
        {
            var claims = new Dictionary<int, int> { { 10, 1 } };
            int[] Pick(int focus, params F[] fighters)
                => Commit.Commit(fighters, claims, NoPressure, NoLone, 10f, null, null, focus);
            F idle = Fighter(1, -1, Option(10, 1.4f));
            F closer = Fighter(2, -1, Option(10, 1.3f));
            F tooFar = Fighter(3, -1, Option(10, 2.1f));
            Check(Pick(-1, idle)[0] < 0, "an unrelated external claim was treated as the player's fight");
            Check(Pick(10, tooFar)[0] < 0, "the support rule pulled a fighter in from out of reach");
            int[] picks = Pick(10, idle, closer);
            Check(picks[0] < 0 && picks[1] == 10, "exactly one teammate should take the ready fight");
            closer.Current = 10;
            Check(Pick(10, idle, closer)[1] == 10, "the teammate dropped the fight on the next pass");
            F engaged = Fighter(4, 11, Option(10, 1.3f), Option(11, 1.4f, incoming: true));
            Check(Pick(10, engaged)[0] == 11, "support displaced a live matchup");
        });
        Test("line footwork spends a short step on an opening and never steps during release or guard", () =>
        {
            var east = new Tactics.Point(1f, 0f);
            var target = new Tactics.Point(1.52f, 0f);
            Groups.Order Order(int left, int right) => new Groups.Order(10, east, default, Groups.Phase.Contact, 0.75f,
                new Tactics.Frame(1, 3, left, right, east, 0f, 0f, 1.25f, true, false, default),
                default, false, false, default, false);
            var centre = Order(2, 3);
            var edge = Order(2, -1);
            var step = new Groups.ExchangeFootwork();
            Check(!step.TryGoal(centre, 0f, 10, default, target, 1.55f, true, false, false, false, out _, out _),
                "a quiet line shuffled without a cue");
            Check(step.TryGoal(centre, 0.2f, 10, default, target, 1.55f, true, true, false, true, out var press, out var pressMove)
                && press.X > 0.2f && press.X <= 0.4f && Math.Abs(press.Y) < 0.01f && pressMove == Groups.ExchangeMove.Press,
                "an opening failed to produce a bounded press straight down the lane");
            Check(!step.TryGoal(centre, 0.25f, 10, default, target, 1.55f, false, true, false, false, out _, out _),
                "an attack or block could not interrupt the step");
            Check(!step.TryGoal(centre, 0.3f, 10, default, new Tactics.Point(1f, 0f), 1.55f, true, false, true, false,
                out _, out _), "the fighter immediately reversed into a backpedal");
            Check(step.TryGoal(centre, 1.2f, 10, default, new Tactics.Point(1f, 0f), 1.55f, true, false, true, false,
                out var back, out var backMove) && back.X <= -0.2f && back.X >= -0.33f && backMove == Groups.ExchangeMove.GiveGround,
                "a close ready threat did not produce a controlled give-ground step");
            var flanker = new Groups.ExchangeFootwork();
            Check(flanker.TryGoal(edge, 0f, 10, default, target, 1.55f, true, true, false, true,
                out var outside, out var outsideMove) && outside.Y > 0.25f && (outside - target).Length <= 1.55f
                && outsideMove == Groups.ExchangeMove.Outside, "an end fighter missed a safe outside angle");
        });
        Test("live 8v8 repair joins the effective line only while keeping the opponent in view", () =>
        {
            float[] x = { 32.1f, 32.2f, 31.2f, 31.1f, 31.5f, 31.2f, 31.2f, 31.0f,
                33.0f, 33.4f, 32.8f, 32.4f, 32.9f, 32.5f, 32.8f, 31.0f };
            float[] y = { 14.8f, 15.8f, 18.1f, 18.9f, 20.4f, 22.3f, 23.1f, 24.4f,
                14.0f, 16.6f, 18.1f, 18.9f, 20.6f, 22.3f, 23.1f, 25.1f };
            float[] angle = { -42, 36, 29, 1, 9, 0, -29, 91, 138, -127, 156, -179, -171, -180, -155, -89 };
            var bodies = x.Select((px, i) => new Tactics.Body(i + 1, i < 8 ? 1 : 2, px, y[i],
                (float)Math.Cos(angle[i] * Math.PI / 180), (float)Math.Sin(angle[i] * Math.PI / 180))).ToArray();
            var front = new Tactics.Frontline();
            var plan = new Groups();
            front.Update(bodies, 0f);
            plan.Update(bodies.Select(b => new Groups.Unit(b.Id, b.Team, b.Position, 1.55f,
                b.Id <= 8 ? b.Id + 8 : b.Id - 8)).ToList(), front, 0f);
            foreach (int id in new[] { 2, 9, 8 })
            {
                var fighter = bodies[id - 1];
                var opponent = bodies[id <= 8 ? id + 7 : id - 9];
                Check(plan.TryGetOrder(id, out var order) && order.HasRepair, $"#{id} no longer reproduces a repair candidate");
                var footwork = new Groups.ExchangeFootwork();
                bool moving = footwork.TryGoal(order, 0f, opponent.Id, fighter.Position, opponent.Position,
                    1.55f, true, false, false, false, out var goal, out var move, fighter.Facing);
                if (id == 8)
                    Check(!moving, "#8 tried to join a line facing away from his fight");
                else
                {
                    Check(moving && move == Groups.ExchangeMove.Repair && goal.Y > fighter.Position.Y + 0.15f,
                        $"#{id} didn't take a safe step toward the line");
                    Check((opponent.Position - goal).Length <= 1.55f, $"#{id} gave up weapon reach");
                    Check(!footwork.TryGoal(order, 0.05f, opponent.Id, fighter.Position, opponent.Position,
                        1.55f, true, false, true, false, out _, out _, fighter.Facing),
                        $"#{id} kept repairing through a ready threat");
                }
            }
        });
        Test("live 8v8 replay: an overextended fighter backs into the gap rather than changing lanes", () =>
        {
            var front = new Tactics.Frontline();
            var plan = new Groups();
            float[] x = { 31.2f, 32.2f, 33.1f, 31.2f, 31.2f, 31.2f, 31.2f, 31.2f,
                32.8f, 33.8f, 33.7f, 32.7f, 32.8f, 32.8f, 32.8f, 32.8f };
            float[] y = { 15.6f, 17.2f, 18.1f, 19.4f, 20.6f, 21.9f, 23.1f, 24.4f,
                15.6f, 17.2f, 19.2f, 19.5f, 20.6f, 21.9f, 23.1f, 24.4f };
            float[] angle = { 0, -30, 91, 33, -29, 29, -29, -29, 151, 150, -147, -147, -151, 151, -151, -151 };
            var bodies = x.Select((px, i) => new Tactics.Body(i + 1, i < 8 ? 1 : 2, px, y[i],
                (float)Math.Cos(angle[i] * Math.PI / 180), (float)Math.Sin(angle[i] * Math.PI / 180))).ToArray();
            front.Update(bodies, 0f);
            var units = bodies.Select(b => new Groups.Unit(b.Id, b.Team, b.Position, 1.55f, b.Id <= 8 ? b.Id + 8 : b.Id - 8)).ToList();
            var self = bodies[2].Position;
            var enemy = bodies[10].Position;
            plan.Update(units, front, 0f);
            Check(!front.EffectiveOf.ContainsKey(3) && plan.TryGetOrder(3, out var order) && order.ReliefTarget == 11,
                "the live outlier was not offered a pullback");
            plan.TryGetOrder(3, out var relief);
            var footwork = new Groups.LineRelief();
            Check(footwork.TryGoal(relief, 0f, 11, self, enemy, 1.55f, out var goal) && goal.X < self.X - 0.7f,
                "the fighter did not give ground");
            var mid = (self + goal) * 0.5f;
            Check((enemy - mid).Length > 1.55f && footwork.TryGoal(default, 0.3f, 11, mid, enemy, 1.55f, out var next)
                && (next - goal).Length < 0.01f, "crossing weapon reach immediately reversed the pullback");
            Check(!footwork.TryGoal(default, 1.3f, 11, goal, new Tactics.Point(38f, 19.2f), 1.55f, out _),
                "the retreat prevented closing on an enemy who did not follow");
            units.Add(new Groups.Unit(20, 2, new Tactics.Point(31.7f, 18.2f), 1.55f, 3));
            plan.Update(units, front, 0.4f);
            Check(plan.TryGetOrder(3, out var blocked) && blocked.ReliefTarget < 0, "the outlier backed into another enemy");
        });
        Test("movement gives an active exchange space, but an involved fighter or an exit is not barred", () =>
        {
            var front = new Tactics.Frontline();
            var plan = new Groups();
            var a = new Tactics.Point(0, 0);
            var b = new Tactics.Point(1.5f, 0);
            var start = new Tactics.Point(0.75f, -0.8f);
            var ahead = new Tactics.Point(0, 1);
            plan.Update(new[] { new Groups.Unit(1, 1, a, 1.55f, 10), new Groups.Unit(10, 2, b, 1.55f, 1),
                new Groups.Unit(2, 1, start, 1.55f) }, front, 0f);
            var detour = plan.KeepClearOfFights(2, start, ahead, 1.15f, _ => true);
            Check(Math.Abs(detour.X) > 0.6f && detour.Y > 0f, "movement threaded the active exchange");
            Check(plan.KeepClearOfFights(2, start, ahead, 1.15f, _ => false).Length == 0f, "a blocked detour overrode terrain");
            Check((plan.KeepClearOfFights(1, start, ahead, 1.15f, _ => true) - ahead).Length < 0.01f,
                "the fight corridor blocked one of its participants");
            Check((plan.KeepClearOfFights(2, new Tactics.Point(0.75f, 0), ahead, 1.15f, _ => true) - ahead).Length < 0.01f,
                "a fighter already in the exchange was not allowed to step out");
        });
        Test("free look stays with the same secondary threat through small range changes", () =>
        {
            var front = new Tactics.Frontline();
            var plan = new Groups();
            var units = new[] { new Groups.Unit(1, 1, default, 1.55f, 10),
                new Groups.Unit(10, 2, new Tactics.Point(1.4f, 0), 1.55f, 1),
                new Groups.Unit(11, 2, new Tactics.Point(0, 2f), 1.55f, 1),
                new Groups.Unit(12, 2, new Tactics.Point(0, -2.2f), 1.55f, 1) };
            plan.Update(units, front, 0f);
            Check(plan.TryGetOrder(1, out var first) && first.Secondary.Y > 0, "the first scan missed the closer threat");
            units[3] = new Groups.Unit(12, 2, new Tactics.Point(0, -1.8f), 1.55f, 1);
            plan.Update(units, front, 0.3f);
            Check(plan.TryGetOrder(1, out var stable) && stable.Secondary.Y > 0, "a small range change stole the fighter's attention");
            units[3] = new Groups.Unit(12, 2, new Tactics.Point(0, -1.1f), 1.55f, 1);
            plan.Update(units, front, 0.6f);
            Check(plan.TryGetOrder(1, out var closer) && closer.Secondary.Y < 0, "a clearly nearer threat could not take priority");
        });
        Test("groups assemble and approach reciprocally before opening individual targeting", () =>
        {
            var front = new Tactics.Frontline();
            var plan = new Groups();
            var bodies = new[] {
                new Tactics.Body(1, 1, 0, -1, 1f, 0f), new Tactics.Body(2, 1, -1.5f, 0, 1f, 0f),
                new Tactics.Body(3, 1, 0, 1, 1f, 0f), new Tactics.Body(10, 2, 19, -1, -1f, 0f),
                new Tactics.Body(11, 2, 19, 0, -1f, 0f), new Tactics.Body(12, 2, 19, 1, -1f, 0f)
            };
            void Update(float now)
            {
                front.Update(bodies, now);
                plan.Update(Array.ConvertAll(bodies, b => new Groups.Unit(b.Id, b.Team, b.Position, 1.55f)), front, now);
            }
            Update(0f);
            Check(plan.TryGetOrder(2, out var trailing) && trailing.Stage == Groups.Phase.Assemble && trailing.Goal.X > -1.25f
                && plan.TryGetOrder(1, out var leader) && leader.Goal.X <= 0.05f, "the trailer did not close up before the march");
            Check(!plan.AllowsTarget(2, 11, 20.5f, 1.55f, false, false), "a fighter committed from spawn");
            Update(2.1f);
            Check(plan.TryGetOrder(2, out var advance) && advance.Stage == Groups.Phase.Advance && advance.Opponent == 10
                && plan.TryGetOrder(11, out var reply) && reply.Opponent == 1 && reply.Forward.X < -0.9f,
                "imperfect lines should still approach the opposing group");
            bodies[3] = new Tactics.Body(10, 2, 4f, -1, -1f, 0f);
            bodies[4] = new Tactics.Body(11, 2, 4f, 0, -1f, 0f);
            bodies[5] = new Tactics.Body(12, 2, 4f, 1, -1f, 0f);
            Update(3f);
            Check(plan.TryGetOrder(1, out var contact) && contact.Stage == Groups.Phase.Contact
                && plan.AllowsTarget(1, 10, 4f, 1.55f, false, false), "the front fighter could not pick a near matchup");
            Check(!plan.AllowsTarget(2, 11, 5.5f, 1.55f, false, false), "a lagging fighter picked a target prematurely");
            var goal = contact.FightGoal(bodies[0].Position, bodies[3].Position, 1.55f, false);
            Check((goal - bodies[3].Position).Length < 1.55f, "formation kept a committed fighter outside weapon reach");
        });
        Test("a detached fighter rejoins its former group unless a threat is already close", () =>
        {
            var front = new Tactics.Frontline();
            var plan = new Groups();
            var bodies = new[] {
                new Tactics.Body(1, 1, 0, -1, 1f, 0f), new Tactics.Body(2, 1, 0, 0, 1f, 0f),
                new Tactics.Body(3, 1, 0, 1, 1f, 0f), new Tactics.Body(4, 1, 0, 2, 1f, 0f),
                new Tactics.Body(5, 1, -12, -1, 1f, 0f), new Tactics.Body(6, 1, -12, 0, 1f, 0f),
                new Tactics.Body(7, 1, -12, 1, 1f, 0f), new Tactics.Body(10, 2, 20, 0, -1f, 0f)
            };
            void Update(float now)
            {
                front.Update(bodies, now);
                plan.Update(Array.ConvertAll(bodies, b => new Groups.Unit(b.Id, b.Team, b.Position, 1.55f)), front, now);
            }
            Update(0f);
            bodies[1] = new Tactics.Body(2, 1, -7, 0, 1f, 0f);
            Update(2f);
            Check(front.Frames[2].Core != front.Frames[1].Core
                && plan.TryGetOrder(2, out var rejoin) && rejoin.Stage == Groups.Phase.Rejoin && rejoin.Goal.X > -1f,
                "the detached fighter did not prefer its former group over the closer unfamiliar one");
            bodies[7] = new Tactics.Body(10, 2, -5, 0, -1f, 0f);
            Update(3f);
            Check(plan.TryGetOrder(2, out var threatened) && threatened.Stage == Groups.Phase.Contact
                && plan.AllowsTarget(2, 10, 2f, 1.55f, false, false), "rejoining prevented answering a nearby enemy");
        });
        Test("fragment repair is a short step that preserves the matchup and yields under pressure", () =>
        {
            var front = new Tactics.Frontline();
            var plan = new Groups();
            var bodies = new[] {
                new Tactics.Body(1, 1, 0, 0, 1f, 0f), new Tactics.Body(2, 1, 0, 1.25f, 1f, 0f),
                new Tactics.Body(3, 1, 0, 2.5f, 1f, 0f), new Tactics.Body(4, 1, 0, 5.2f, 1f, 0f),
                new Tactics.Body(5, 1, 0, 6.45f, 1f, 0f), new Tactics.Body(10, 2, 1.25f, 5.2f, -1f, 0f)
            };
            front.Update(bodies, 0f);
            var units = bodies.Select(b => new Groups.Unit(b.Id, b.Team, b.Position, 1.55f,
                target: b.Id == 4 ? 10 : b.Id == 10 ? 4 : -1)).ToList();
            plan.Update(units, front, 0f);
            Check(plan.TryGetOrder(4, out var order) && order.HasRepair && order.LocalFrame.HasAllies, "the smaller fragment had no route back");
            Tactics.Point self = bodies[3].Position, enemy = bodies[5].Position;
            Tactics.Point step = self + order.RepairStep(self, enemy, 1.55f, bodies[3].Facing);
            Check(step.Y < self.Y - 0.3f && (enemy - step).Length <= 1.55f, "the repair did not preserve attack reach");
            units.Add(new Groups.Unit(11, 2, new Tactics.Point(0f, 4f), 1.55f, 4));
            plan.Update(units, front, 0.3f);
            Check(plan.TryGetOrder(4, out var pressed) && pressed.UnderPressure
                && pressed.RepairStep(self, enemy, 1.55f, bodies[3].Facing).Length == 0f,
                "repair pushed a fighter into a second threat");
        });
        Test("distant mutual intent permits a sustained better approach", () =>
        {
            F f = Fighter(1, 10, Option(10, 17f, 0.01f, true), Option(11, 5f, 1f));
            f.CurrentIncoming = true;
            Check(Plan(0f, f)[0] == 10, "ordinary changes must settle");
            Check(Plan(1f, f)[0] == 11, "17m mutual intent became a permanent combat lock");
        });
        Test("optional footwork keeps its step, then settles without delaying a chase", () =>
        {
            Groups.Order Align(float y, bool pressured = false, Tactics.Point secondary = default)
                => new Groups.Order(10, new Tactics.Point(1, 0), default, Groups.Phase.Contact, 0.75f,
                    new Tactics.Frame(1, 3, 2, 3, new Tactics.Point(1, 0), 0f, y, 1.25f, true, false, default),
                    default, false, pressured, secondary, pressured);
            var footwork = new Groups.Footwork();
            var enemy = new Tactics.Point(1.2f, 0);
            var smallStep = footwork.Goal(Align(1f), 1f, 10, default, enemy, 1.55f, false);
            var halfway = new Tactics.Point(0, 0.2f);
            var changed = footwork.Goal(Align(-1f), 1.1f, 10, halfway, enemy, 1.55f, false);
            Check(smallStep.Y > 0.3f && (smallStep - changed).Length < 0.01f, "a new formation sample reversed an unfinished step");
            var nearlyThere = new Tactics.Point(0, 0.4f);
            Check((footwork.Goal(Align(-1f), 1.2f, 10, nearlyThere, enemy, 1.55f, false) - nearlyThere).Length < 0.01f,
                "the fighter immediately stepped back after reaching its lane");
            var retreating = new Tactics.Point(2.5f, 0);
            var chase = footwork.Goal(Align(-1f), 1.25f, 10, nearlyThere, retreating, 1.55f, false);
            Check((chase - retreating).Length < 1.55f, "the cooldown delayed closing on a retreating opponent");
            footwork.Goal(Align(1f), 2f, 10, default, enemy, 1.55f, false);
            var pressured = Align(1f, true, new Tactics.Point(0.6f, 1f));
            var evasion = footwork.Goal(pressured, 2.1f, 10, halfway, enemy, 1.55f, false);
            Check(evasion.Y < halfway.Y - 0.2f && (evasion - enemy).Length <= 1.55f,
                "an old alignment step took precedence over a new threat");
        });
        Test("new group matchup settles briefly but an enemy in strike range can interrupt", () =>
        {
            var context = new Commit.CombatContext { StabilizeGroupOpening = true, AtFrontContact = _ => true };
            F fighter = Fighter(1, 10, Option(10, 2.8f), Option(11, 2.2f, 3f, incoming: true));
            fighter.Reach = 1.55f;
            fighter.HoldTarget = 10;
            fighter.HoldAge = 0.3f;
            Check(Commit.Commit(new[] { fighter }, NoExternal, NoPressure, NoLone, 1f, context, null)[0] == 10
                && fighter.Why == "keep:group-opening", "nearby intent stole the first matchup prematurely");
            fighter.Options = new[] { Option(10, 2.8f), Option(11, 1.25f, 3f, incoming: true) };
            Check(Commit.Commit(new[] { fighter }, NoExternal, NoPressure, NoLone, 1.3f, context, null)[0] == 11,
                "the opening hold suppressed a real threat");
        });
        Test("credible local attack breaks an out-of-reach opening without stealing a viable matchup", () =>
        {
            var context = new Commit.CombatContext
            {
                StabilizeGroupOpening = true,
                AtFrontContact = _ => true,
                Imminent = (_, enemy) => enemy == 11
            };
            F fighter = Fighter(1, 10, Option(10, 1.6f), Option(11, 1.1f, incoming: true));
            fighter.Reach = 1.55f;
            fighter.HoldTarget = 10;
            fighter.HoldAge = 0.3f;
            Check(Commit.Commit(new[] { fighter }, NoExternal, NoPressure, NoLone, 1f, context, null)[0] == 11,
                "the temporary opening hold kept a target the fighter could not reach");
            fighter.Options[0] = Option(10, 1.4f);
            Check(Commit.Commit(new[] { fighter }, NoExternal, NoPressure, NoLone, 1.3f, context, null)[0] == 10,
                "a side threat stole a strike-reachable matchup");
            fighter.Options[0] = Option(10, 1.6f);
            fighter.Held = true;
            Check(Commit.Commit(new[] { fighter }, NoExternal, NoPressure, NoLone, 1.6f, context, null)[0] == 10,
                "a side threat took over during an in-flight swing");
        });
        Test("old 15m threshold cannot cause 2v2 flip flop", () =>
        {
            int changes = 0, current = 10;
            for (int pass = 0; pass < 120; pass++)
            {
                F f = Fighter(1, current, Option(10, pass % 2 == 0 ? 14.8f : 17f, 0.01f, true),
                    Option(11, 5f, 1f));
                f.CurrentIncoming = current == 10;
                int next = Plan(pass * 0.31f, f)[0];
                if (next != current) changes++;
                current = next;
            }
            Check(changes == 1 && current == 11, $"expected one useful approach correction, got {changes}");
        });
        Test("2v2 ai143: incoming enemy beats the player's opponent before contact locks", () =>
        {
            var focus = new Tactics.PlayerFocus();
            int playerTarget = focus.Update(new Tactics.Point(0, 0), new Tactics.Point(0, 1),
                new[] { new Tactics.Body(297, 2, 0, 2.5f), new Tactics.Body(298, 2, 1.9f, 2.1f) }, 8.60f);
            var coverage = new Dictionary<int, int> { [playerTarget] = 1 };
            F ally = Fighter(299, 297, Option(297, 2.53f, 0.83f), Option(298, 1.88f, 0.96f, incoming: true));
            ally.CurrentInMeleeFront = true;
            ally.HoldTarget = 297;
            ally.HoldAge = 0.2f;
            Check(playerTarget == 297, "player did not claim the enemy directly ahead");
            Check(Commit.Commit(new[] { ally }, coverage, NoPressure, NoLone, 8.60f, null, null)[0] == 298,
                "the player's teammate joined a covered fight while taking pressure");
        });
        Test("a caught mistake must yield after the old swing, even without a player claim", () =>
        {
            F ally = Fighter(299, 297, Option(297, 2.5f, 5f), Option(298, 1.9f, 0.01f, incoming: true));
            ally.CurrentInMeleeFront = true;
            ally.Held = true;
            Check(Plan(0f, ally)[0] == 297, "retargeted mid-swing");
            ally.Held = false;
            Check(Plan(0.31f, ally)[0] == 298, "physical contact suppressed an unanswered threat");
        });
        Test("comparable incoming approach is preferred without a permanent mutual lock", () =>
        {
            F ally = Fighter(299, 297, Option(297, 52f, 1.1f), Option(298, 53f, 1f, incoming: true));
            Check(Plan(0f, ally)[0] == 297, "approach intent changed without confirmation");
            Check(Plan(1f, ally)[0] == 298, "comparable incoming enemy was ignored on approach");
            ally.Current = 298;
            ally.Options = new[] { Option(298, 22f, 0.01f, incoming: true), Option(297, 5f, 1f) };
            Plan(2f, ally);
            Check(Plan(3f, ally)[0] == 297, "a distant approach intent became a combat lock");
        });
        Test("ai143 opening: detached teammate answers a validated approach before and after the player makes contact", () =>
        {
            var front = new Tactics.Frontline();
            var focus = new Tactics.PlayerFocus();
            var playerLook = new Tactics.Point(0, 1);
            F ally = Fighter(299, 297);
            ally.BackLine = true;
            var context = Context(canAttack: false);
            foreach (var step in new[] { (Time: 1.25f, PlayerY: 26f, EnemyY: 53f), (Time: 6.15f, PlayerY: 22f, EnemyY: 26f) })
            {
                var player = new Tactics.Body(296, 3, 0, step.PlayerY);
                var opponent = new Tactics.Body(297, 2, 0, step.EnemyY);
                var incoming = new Tactics.Body(298, 2, 2, step.EnemyY + 0.7f);
                front.Update(new[] { player, new Tactics.Body(299, 3, 0, 0), opponent, incoming }, step.Time);
                var line = front.Frames[299];
                bool playerEngaged = step.Time > 2f;
                Check(line.Rejoining && line.Contact == playerEngaged, "fixture did not exercise detached opening and contact");
                var coverage = new Dictionary<int, int>();
                int target = focus.Update(player.Position, playerLook, new[] { opponent, incoming }, step.Time);
                Check(target == (playerEngaged ? 297 : -1), "player focus does not match opening/contact");
                if (target >= 0) coverage[target] = 1;
                ally.Options = new[] {
                    Option(297, opponent.Position.Length, 1.1f),
                    new C(298, 1f, incoming.Position.Length, 0.99f, true, flank: true)
                };
                float range = Commit.IncomingApproachRange(ally.Options, coverage);
                bool answering = incoming.Position.Length <= range;
                int firstPick = Commit.Commit(new[] { ally }, coverage, NoPressure, NoLone, step.Time, context, null)[0];
                if (!playerEngaged) Check(firstPick == 297, "unconfirmed approach replaced the incumbent");
                int pick = Commit.Commit(new[] { ally }, coverage, NoPressure, NoLone, step.Time + 0.94f, context, null)[0];
                Check(pick == 298 && !line.ShouldRecover(answering),
                    "group recovery intercepted a validated incoming matchup");
                Check(line.ShouldRecover(hasUrgentMatchup: false),
                    "an ordinary chase overrode regroup");
                ally.Current = pick;
            }
        });
        Test("covered target gives way to a free enemy without needing a second managed attacker", () =>
        {
            F ally = Fighter(1, 10, Option(10, 2f, 50f), Option(11, 3f, 0.01f));
            ally.CurrentInMeleeFront = true;
            int[] pick = Commit.Commit(new[] { ally }, new Dictionary<int, int> { [10] = 1 }, NoPressure, NoLone, 0f, null, null);
            Check(pick[0] == 11, "player coverage did not enable a peel");
        });
        Test("a covered enemy threatening me cannot be forbidden as an answer", () =>
        {
            F ally = Fighter(1, -1, Option(10, 2f, incoming: true), Option(11, 2f, 99f));
            int[] pick = Commit.Commit(new[] { ally }, new Dictionary<int, int> { [10] = 1 }, NoPressure, NoLone, 0f, null, null);
            Check(pick[0] == 10, "coverage suppressed a real immediate threat");
        });
        Test("player claim is unique, persistent across glances, and expires", () =>
        {
            var focus = new Tactics.PlayerFocus();
            Tactics.Body[] enemies = { new Tactics.Body(10, 2, 0, 2), new Tactics.Body(11, 2, 2, 2) };
            Tactics.Point pos = new Tactics.Point(0, 0);
            Check(focus.Update(pos, new Tactics.Point(0, 1), enemies, 0f) == 10, "direct look did not give focus");
            Check(focus.Update(pos, new Tactics.Point(1, 1), enemies, 0.31f) == 10, "single glance stole the player's claim");
            Check(focus.Update(pos, new Tactics.Point(1, 1), enemies, 0.62f) == 11, "persistent focus did not transfer");
            Check(focus.Update(pos, new Tactics.Point(0, -1), enemies, 1f) == 11, "short look away dropped coverage");
            Check(focus.Update(pos, new Tactics.Point(0, -1), enemies, 2f) == -1, "stale player coverage lingered");
        });
        Test("frontage blocks a chase but not an immediate threat or existing action", () =>
        {
            var context = Context(canAttack: false);
            context.CanPursue = (actor, victim) => victim != 10;
            F ally = Fighter(1, 10, Option(10, 2f, 99f), Option(11, 3f, 0.01f));
            ally.CurrentInMeleeFront = true;
            Check(Commit.Commit(new[] { ally }, NoExternal, NoPressure, NoLone, 0f, context, null)[0] == 11,
                "frontage rejection was ignored by contact retention");
            ally.Held = true;
            Check(Commit.Commit(new[] { ally }, NoExternal, NoPressure, NoLone, 0.3f, context, null)[0] == 10,
                "frontage rejection redirected an existing action");
            ally.Held = false;
            ally.Options = new[] { Option(10, 2f, 99f, incoming: true), Option(11, 3f) };
            Check(Commit.Commit(new[] { ally }, NoExternal, NoPressure, NoLone, 0.6f, context, null)[0] == 10,
                "frontage restricted an actor from answering a present threat");
        });
        Test("live-scene perception: one group per team, effective fragments, super-effective border", () =>
        {
            // the exact configuration the user staged and judged in the sim,
            // under the final model: groups are proximity-only (one per team);
            // the line hole creates two EFFECTIVE groups inside each group;
            // #5/#13 are scattered (in the group, out of formation); #12 is
            // moderately displaced (~1.5m) and stays in formation. Each side's
            // bigger fragment (4 vs 3) is SUPER effective, so a straight line
            // of contact exists between the two super effective groups only.
            var front = new Tactics.Frontline();
            var bodies = new[] {
                new Tactics.Body(1, 1, 31.0f, 16.3f), new Tactics.Body(2, 1, 30.6f, 17.3f),
                new Tactics.Body(3, 1, 30.7f, 18.3f), new Tactics.Body(4, 1, 29.3f, 18.7f),
                new Tactics.Body(5, 1, 28.6f, 22.1f), new Tactics.Body(6, 1, 30.3f, 21.6f),
                new Tactics.Body(7, 1, 30.6f, 22.8f), new Tactics.Body(8, 1, 30.1f, 23.9f),
                new Tactics.Body(9, 2, 32.1f, 16.0f), new Tactics.Body(10, 2, 31.7f, 17.1f),
                new Tactics.Body(11, 2, 32.0f, 18.2f), new Tactics.Body(12, 2, 30.5f, 18.9f),
                new Tactics.Body(13, 2, 29.7f, 21.1f), new Tactics.Body(14, 2, 31.7f, 21.8f),
                new Tactics.Body(15, 2, 32.1f, 22.9f), new Tactics.Body(16, 2, 31.6f, 24.0f)
            };
            front.Update(bodies, 0f);
            // groups are proximity-only: each team is ONE group, holes do not split it
            Check(front.Frames[1].Core == front.Frames[8].Core, "team1 proximity group fragmented");
            Check(front.Frames[9].Core == front.Frames[16].Core, "team2 proximity group fragmented");
            Check(front.Frames[5].Core == front.Frames[1].Core, "scattered member lost group membership");
            Check(!front.Frames[5].InFormation && !front.Frames[13].InFormation, "scattered pair counted as formation");
            Check(front.Frames[12].InFormation, "moderately displaced member wrongly excluded from formation");
            // effective groups: contiguous in-formation runs inside the group
            Check(front.EffectiveOf[1] == front.EffectiveOf[4] && front.EffectiveOf[6] == front.EffectiveOf[8]
                && front.EffectiveOf[1] != front.EffectiveOf[6], "team1 line hole did not create two effective groups");
            Check(front.EffectiveSize[front.EffectiveOf[1]] == 4 && front.EffectiveSize[front.EffectiveOf[6]] == 3,
                "effective fragment sizes wrong");
            // 4 > 3 -> the upper fragment is super effective on both sides;
            // neither group is complete (scattered members exist)
            Check(front.SuperGroups.Contains(front.Frames[1].Core), "team1 super effective group missing");
            Check(front.SuperGroups.Contains(front.Frames[9].Core), "team2 super effective group missing");
            Check(front.SuperEffectiveKey[front.Frames[1].Core] == front.EffectiveOf[1], "wrong super fragment");
            Check(!front.CompleteGroups.Contains(front.Frames[1].Core), "scattered group called complete");

            // tag like the sim does, then judge the line of contact
            var tagged = new System.Collections.Generic.List<Tactics.Body>();
            foreach (Tactics.Body b in bodies)
            {
                var fr = front.Frames[b.Id];
                bool super = front.SuperEffectiveKey.TryGetValue(fr.Core, out int sk)
                    && front.EffectiveOf.TryGetValue(b.Id, out int eff) && eff == sk;
                tagged.Add(new Tactics.Body(b.Id, b.Team, b.Position.X, b.Position.Y, 0f, 0f, fr.Core, fr.InFormation, super));
            }
            var victim = new Dictionary<int, int> {
                {1,9},{2,10},{3,11},{4,12},{5,13},{6,14},{7,15},{8,16},
                {9,1},{10,2},{11,3},{12,4},{13,5},{14,6},{15,7},{16,8} };
            var clashes = Tactics.Clashes(tagged, (a, b) => a != b, 3f,
                (a, b) => victim.TryGetValue(a, out int v) && v == b);
            // one straight border between the two super effective groups; the
            // lower fragments fight a LOCAL group fight with no line of contact
            Check(clashes.Count == 1, "expected exactly one super-effective confrontation, got " + clashes.Count);
            Check(clashes[0].Midpoints.Count == 4, "border not limited to the super effective pairs");
            foreach (var mid in clashes[0].Midpoints)
                Check(mid.X > 29.6f && mid.Y < 20f, "border dragged off the super effective line");
            var seg = Tactics.StraightBorder(clashes[0].Midpoints);
            Check(seg.Points != null && seg.Points.Length == 2, "line of contact is not a straight segment");
        });

        Test("live-scene formations follow nearby teammates after the sides cross", () =>
        {
            Tactics.Body Body(int id, int team, float x, float y, float degrees)
            {
                double angle = degrees * Math.PI / 180;
                return new Tactics.Body(id, team, x, y, (float)Math.Cos(angle), (float)Math.Sin(angle));
            }

            var front = new Tactics.Frontline();
            // The two upper fragments crossed their opponents; the lower fragments did not.
            var staged = new[] {
                Body(1, 1, 32.9f, 16.0f, -170), Body(2, 1, 32.5f, 18.2f, -156),
                Body(3, 1, 32.0f, 19.2f, -164), Body(4, 1, 32.6f, 17.1f, -166),
                Body(5, 1, 29.4f, 22.4f, -69), Body(6, 1, 30.6f, 21.4f, 23),
                Body(7, 1, 30.6f, 22.8f, 1), Body(8, 1, 30.1f, 23.9f, 4),
                Body(9, 2, 31.4f, 15.7f, 10), Body(10, 2, 31.1f, 17.6f, 24),
                Body(11, 2, 30.5f, 18.8f, 16), Body(12, 2, 31.3f, 16.8f, 14),
                Body(13, 2, 29.9f, 21.1f, 111), Body(14, 2, 31.6f, 21.8f, -157),
                Body(15, 2, 31.7f, 22.9f, -179), Body(16, 2, 31.6f, 24.0f, -176)
            };
            var approach = Array.ConvertAll(staged, b =>
                Body(b.Id, b.Team, b.Team == 1 ? 20f : 40f, b.Position.Y, b.Team == 1 ? 0f : 180f));
            front.Update(approach, 0f);
            front.Update(staged, 1f);

            Check(front.Frames[1].Forward.X > 0.9f && front.Frames[9].Forward.X < -0.9f,
                "formation detection changed the remembered movement axes");
            Check(front.Frames[1].Core == front.Frames[8].Core && front.Frames[9].Core == front.Frames[16].Core,
                "opposite facing split a proximity group");
            Check(front.EffectiveSize.Count == 4, "expected four formations in two physical groups");
            foreach (var (key, members) in new[] { (1, new[] { 1, 2, 3, 4 }), (6, new[] { 6, 7, 8 }),
                (9, new[] { 9, 10, 11, 12 }), (14, new[] { 14, 15, 16 }) })
                foreach (int id in members)
                    Check(front.EffectiveOf.TryGetValue(id, out int effective) && effective == key,
                        $"fighter #{id} lost its local formation");
            Check(front.EffectiveForward[1].X < -0.9f && front.EffectiveForward[6].X > 0.9f
                && front.EffectiveForward[9].X > 0.9f && front.EffectiveForward[14].X < -0.9f,
                "formation axes did not follow local headings");
            Check(!front.Frames[5].InFormation && !front.Frames[13].InFormation,
                "sideways duel was counted as formation");
            Check(front.SuperEffectiveKey[1] == 1 && front.SuperEffectiveKey[9] == 9,
                "the 4-member formations should be super effective");

            var tagged = Array.ConvertAll(staged, b =>
            {
                var frame = front.Frames[b.Id];
                bool super = front.EffectiveOf.TryGetValue(b.Id, out int effective)
                    && front.SuperEffectiveKey[frame.Core] == effective;
                return new Tactics.Body(b.Id, b.Team, b.Position.X, b.Position.Y,
                    b.Facing.X, b.Facing.Y, frame.Core, frame.InFormation, super);
            });
            var clashes = Tactics.Clashes(tagged, (a, b) => a != b, fighting: (a, b) => Math.Abs(a - b) == 8);
            Check(clashes.Count == 1 && clashes[0].Midpoints.Count == 4,
                "expected one contact line between the two reversed formations");

            staged[0] = Body(1, 1, 32.9f, 16.0f, 90);
            front.Update(staged, 2f);
            Check(front.EffectiveSize[2] == 3 && front.EffectiveSize[6] == 3 && !front.Frames[1].InFormation
                && !front.SuperEffectiveKey.ContainsKey(1),
                "turning one member out should keep both smaller lines but clear the super effective key");
        });

        Test("frontline retains orientation after contact and limits lane drift", () =>
        {
            var front = new Tactics.Frontline();
            Tactics.Body[] setup = { new Tactics.Body(1, 1, -2, 0), new Tactics.Body(2, 1, 0, 0),
                new Tactics.Body(3, 1, 2, 0), new Tactics.Body(10, 2, 0, 9) };
            front.Update(setup, 0f);
            Check(!front.Frames[2].Contact && front.Frames[2].Forward.Y > 0.99f, "bad approach axis");
            setup[3] = new Tactics.Body(10, 2, 0, -1);
            front.Update(setup, 1f);
            var line = front.Frames[2];
            Check(line.Contact && line.Forward.Y > 0.99f, "overlapping lines reversed forward");
            var lane = line.Constrain(new Tactics.Point(9, 9));
            Check(Math.Abs(lane.X) <= 0.66f && lane.Y <= 1.81f, "failed to keep the local interval");
        });
        Test("stationary front cannot clamp an allowed target outside approach and strike range", () =>
        {
            var front = new Tactics.Frontline();
            var target = new Tactics.Body(10, 2, 0, 4.6f);
            front.Update(new[] { new Tactics.Body(1, 1, -2, 0), new Tactics.Body(2, 1, 0, 0),
                new Tactics.Body(3, 1, 2, 0), target }, 0f);
            var line = front.Frames[2];
            const float reach = 1.55f;
            Check(line.Contact && !line.ShouldRecover(false), "fixture target was not accepted");
            var orbit = new Tactics.Point(0, target.Position.Y - 0.85f * reach);
            Check((line.Constrain(orbit) - target.Position).Length > 1.25f * reach,
                "fixture would not have stalled under the old lane clamp");
            var close = line.FightGoal(new Tactics.Point(0, 0), target.Position, reach, false);
            Check((close - target.Position).Length + 0.18f <= reach + 0.001f,
                "allowed close step cannot reach strike distance even with no obstacles");
            var lead = new Tactics.Point(0, 2.5f);
            var approach = line.Advance(lead, new Tactics.Point(1, 1), 2f);
            Check(approach.Y > lead.Y, "first contact pulled the line backward");
        });
        Test("a quiet reachable engagement holds the line instead of cycling range", () =>
        {
            var front = new Tactics.Frontline();
            var self = new Tactics.Point(0, 0);
            var target = new Tactics.Body(10, 2, 0, 1f);
            Tactics.Body[] bodies = { new Tactics.Body(1, 1, -1, 0), new Tactics.Body(2, 1, 0, 0),
                new Tactics.Body(3, 1, 1, 0), target };
            for (int i = 0; i < 30; i++)
            {
                front.Update(bodies, i * 0.31f);
                Check((front.Frames[2].FightGoal(self, target.Position, 1.5f, false) - self).Length == 0,
                    "quiet matchup moved despite already being in range and in line");
            }
            Check(front.Frames[2].FightGoal(self, target.Position, 1.5f, true).Y < 0f,
                "real pressure did not make space");
        });
        Test("20v20 frontage and backline bias cannot erase path-valid opening assignments", () =>
        {
            var fighters = Enumerable.Range(0, 20).Select(i =>
            {
                var f = Fighter(i, i + 100, new C(i + 100, 1, 9f, -0.1f, false, flank: true));
                f.BackLine = true;
                return f;
            }).ToArray();
            Check(Plan(10.07f, fighters).SequenceEqual(Enumerable.Range(100, 20)), "the front dropped valid assignments");
            foreach (F fighter in fighters) fighter.Current = -1;
            Check(Plan(10.38f, fighters).SequenceEqual(Enumerable.Range(100, 20)), "the front could not advance from unassigned");
        });
        Test("free teammate covers an uncovered member of a local player-assisted 2v1 without waiting five seconds", () =>
        {
            F ally = Fighter(225, 226, Option(226, 4.1f, 50f, ally: 224),
                new C(223, 0.13f, 5.6f, 0.87f, false, pressuredAlly: 224, crossing: 1, flank: true));
            ally.BackLine = true;
            ally.HoldTarget = 226;
            ally.HoldAge = 0.1f;
            F engaged = Fighter(224, 226, Option(226, 2.5f, 1f, incoming: true), Option(223, 5.1f, 0.13f, ally: 224));
            Check(Plan(11.08f, ally, engaged).SequenceEqual(new[] { 223, 226 }),
                "the free teammate kept doubling up instead of covering the player");
            ally.Held = true;
            Check(Plan(11.39f, ally, engaged)[0] == 226, "relief interrupted a swing");
        });
        Test("guard requires a visible credible attack, not just commitment or proximity", () =>
        {
            Check(!Tactics.CanGuard(false, false, true, 1, 1, 1, 1.5f), "idle committed opponent caused a block");
            Check(!Tactics.CanGuard(false, true, false, 1, 1, 1, 1.5f), "unrelated windup caused a block");
            Check(!Tactics.CanGuard(true, false, false, 1, 0.45f, 1, 1.5f), "off-line release caused a block");
            Check(!Tactics.CanGuard(true, false, true, -1, 1, 1, 1.5f), "unseen rear release caused a block");
            Check(!Tactics.CanGuard(true, false, true, 1, 1, 3, 1.5f), "out-of-range release caused a block");
            Check(Tactics.CanGuard(true, false, true, 0.6f, 0.66f, 1, 1.5f), "visible committed release was missed");
            Check(Tactics.CanGuard(true, false, false, 0.6f, 0.98f, 1, 1.5f), "credible incidental release was missed");
        });
        Test("free facing preserves a close matchup and yields to exact attack aim or a guard", () =>
        {
            var target = new Tactics.Point(0, 1);
            var front = new Tactics.Point(1, 0);
            var pressure = new Tactics.Point(-1, 0);
            var guard = new Tactics.Point(-0.8f, 0.6f);
            var scan = Tactics.CombatFacing(target, target, front, pressure, default, attacking: false, closingIn: true);
            Check(scan.X < -0.25f && Tactics.Point.Dot(scan, target) > 0.85f, "free look lost either threat or matchup");
            Check((Tactics.CombatFacing(scan, target, front, pressure, guard, false, true) - scan).Length < 0.01f,
                "guard recentered an already covered threat");
            Check(Tactics.CombatFacing(scan, target, front, pressure, guard, true, true).Y == 1f, "guard pulled attack off target");
            Check(Tactics.CombatFacing(target, target, front, default, default, false, false).X == 1f, "advance turned off the front");
            Check(Tactics.CombatFacing(target, default, front, pressure, guard, true, true).Length == 0f,
                "missing commitment turned an in-flight swing toward a different enemy");
        });
        Test("a live rear approach earns free look and a lateral step, not a blind release", () =>
        {
            var target = new Tactics.Point(1.3f, 0);
            var rear = new Tactics.Point(-2f, 0);
            var scan = Tactics.CombatFacing(target, target, target, rear, default, attacking: false, closingIn: true);
            Check(Tactics.Point.Dot(scan, target.Unit) > 0.99f, "rear approach forced a blind turn away from the known opponent");
            Check(!Tactics.GroupViewSafe(scan, target, rear), "allowed an attack that would expose the rear");
            var urgent = Tactics.CombatFacing(target, target, target, rear, default, false, true, urgent: true);
            Check(Tactics.Point.Dot(urgent, rear.Unit) > 0.55f, "did not cover an imminent rear strike");
            Check(float.IsNegativeInfinity(Tactics.GroupAttentionScore(2, 3, -1, false, 0, 1, false)),
                "idle bystander stole attention");
            Check(Tactics.GroupAttentionScore(2, 3, -1, false, 0.6f, 1, false) > 0,
                "approaching enemy was ignored until it committed");
        });
        Test("unassigned fighters commit locally at contact without both taking the same opponent", () =>
        {
            var context = new Commit.CombatContext { AtFrontContact = _ => true };
            F a = Fighter(1, -1, Option(10, 2f, 0.2f), Option(11, 3f, 0.05f), Option(12, 10f, 9f, incoming: true));
            F b = Fighter(2, -1, Option(10, 2.1f, 0.18f), Option(11, 2.5f, 0.1f), Option(12, 9f, 10f, incoming: true));
            var picks = Commit.Commit(new[] { a, b }, NoExternal, NoPressure, NoLone, 0f, context, null);
            Check(picks.SequenceEqual(new[] { 10, 11 }), "fresh contact chased distant intent or duplicated a local assignment");
        });
        Test("another enemy's targeting intent does not peel a fighter off a strike-ready matchup", () =>
        {
            var context = new Commit.CombatContext { AtFrontContact = _ => true };
            F f = Fighter(1, 10, Option(10, 1.3f, 0.05f), Option(11, 2f, 9f, incoming: true));
            int Pick(float t) => Commit.Commit(new[] { f }, NoExternal, NoPressure, NoLone, t, context, null)[0];
            Check(Pick(0f) == 10, "secondary intent replaced a viable close commitment");
            f.Options[1] = new C(11, 9f, 2f, 0.9f, incoming: true, recentHit: true);
            Check(Pick(0.31f) == 11, "fighter ignored the enemy that had actually hit it");
        });
        Test("a protective exit preserves a reachable matchup without locking out an actual strike", () =>
        {
            var context = new Commit.CombatContext { AtFrontContact = _ => true, RepositioningUnderPressure = _ => true };
            F f = Fighter(1, 10, new C(10, 0.05f, 1.3f, 0.20f, incoming: false), Option(11, 1.2f, 9f, incoming: true));
            int Pick(float t) => Commit.Commit(new[] { f }, NoExternal, NoPressure, NoLone, t, context, null)[0];
            Check(Pick(0f) == 10, "looking aside during a safe exit dropped an enemy still in reach");
            f.Options[1] = new C(11, 9f, 1.2f, 0.9f, incoming: true, recentHit: true);
            Check(Pick(0.31f) == 11, "an actual hit did not override protection of the old matchup");
        });
        Test("split friendly groups and a separated agent use local rejoin hysteresis", () =>
        {
            var front = new Tactics.Frontline();
            var bodies = new List<Tactics.Body> {
                new Tactics.Body(1, 1, 0, 0), new Tactics.Body(2, 1, 1, 0), new Tactics.Body(3, 1, -1, 0),
                new Tactics.Body(4, 1, 0, -9), new Tactics.Body(5, 1, 20, 0), new Tactics.Body(6, 1, 21, 0),
                new Tactics.Body(10, 2, 0, 3), new Tactics.Body(11, 2, 20, 3)
            };
            front.Update(bodies, 0f);
            Check(front.Frames[1].Group != front.Frames[5].Group, "separate groups collapsed into one centroid");
            Check(front.Frames[4].Rejoining && front.Frames[4].Group == front.Frames[1].Group, "straggler did not pick a nearby group");
            bodies[3] = new Tactics.Body(4, 1, 0, -5);
            front.Update(bodies, 0.31f);
            Check(front.Frames[4].Rejoining, "rejoin ended before getting back in formation");
            bodies[3] = new Tactics.Body(4, 1, 0, -3);
            front.Update(bodies, 0.62f);
            Check(!front.Frames[4].Rejoining, "rejoin did not finish near allies");
        });
        Test("arrival within recovery tolerance exits rejoin even on an uneven front", () =>
        {
            var front = new Tactics.Frontline();
            var bodies = new[] {
                new Tactics.Body(1, 1, 0, 0), new Tactics.Body(2, 1, 1.5f, 2), new Tactics.Body(3, 1, 3, 4),
                new Tactics.Body(4, 1, 4.5f, 6), new Tactics.Body(5, 1, -0.5f, 1), new Tactics.Body(6, 1, 16, 8f),
                new Tactics.Body(7, 2, 2, 12)
            };
            front.Update(bodies, 0f);
            var line = front.Frames[6];
            Check(line.Rejoining, "fixture did not enter rejoin");
            var oldGoal = line.Forward * (line.Depth - 0.8f) + line.Lateral * line.Side;
            float nearestOld = bodies.Take(5).Min(b => (oldGoal - b.Position).Length);
            if (nearestOld <= 3.5f)
                throw new Exception($"probe: oldGoal=({oldGoal.X:F1},{oldGoal.Y:F1}) nearest={nearestOld:F2} depth={line.Depth:F1} side={line.Side:F1} fwd=({line.Forward.X:F2},{line.Forward.Y:F2}) group={line.Group} members={line.Members}");
            Check(nearestOld > 3.5f,
                "fixture would have cleared rejoin at the old goal");
            var goal = line.RecoveryGoal;
            var stop = goal + (bodies[5].Position - goal).Unit * (Tactics.RecoveryStop - 0.01f);
            bodies[5] = new Tactics.Body(6, 1, stop.X, stop.Y);
            front.Update(bodies, 0.31f);
            Check(!front.Frames[6].Rejoining, "movement stopped before the rejoin exit could clear");
        });
        Test("physical engagement has an enter exit hysteresis band", () =>
        {
            F f = Fighter(1, 10, Option(10, 3f, 0.01f, true), Option(11, 1f, 20f));
            f.CurrentIncoming = true;
            Check(Plan(0f, f)[0] == 10, "contact not retained");
            f.Options = new[] { Option(10, 4f, 0.01f, false), Option(11, 1f, 20f) };
            f.CurrentIncoming = false;
            Check(Plan(1f, f)[0] == 10, "engagement dropped inside hysteresis");
            f.Options = new[] { Option(10, 4.6f, 0.01f), Option(11, 1f, 20f) };
            Plan(2f, f);
            Check(Plan(3f, f)[0] == 11, "engagement never released outside hysteresis");
        });
        Test("blocked mutual target is not retained", () =>
        {
            F f = Fighter(1, 10, Option(11));
            f.CurrentIncoming = true;
            f.CurrentBlocked = true;
            f.HoldTarget = 10;
            f.HoldAge = 0f;
            Check(Plan(0f, f)[0] == 11, "blocked mutual/write hold prevented recovery");
        });
        Test("in flight action cannot be retargeted", () =>
        {
            F f = Fighter(1, 10, Option(10), Option(11, 1f, 100f, true));
            f.Held = true;
            Check(Plan(0f, f)[0] == 10, "committed swing changed targets");
        });
        Test("incoming tier wins even against an arbitrarily high lower grade", () =>
        {
            F f = Fighter(1, -1, Option(10, 1f, 100000f), Option(11, 2f, 0.001f, true));
            Check(Plan(0f, f)[0] == 11, "grade crossed a tier boundary");
        });
        Test("cross agent arbitration uses tiers before grades", () =>
        {
            F ordinary = Fighter(1, -1, Option(10, 2f, 100000f), Option(11, 3f));
            F helper = Fighter(2, -1, Option(10, 2f, 0.001f, ally: 30));
            var pressure = new Dictionary<int, float> { [30] = 6f };
            int[] result = Commit.Commit(new[] { ordinary, helper }, NoExternal, pressure, NoLone, 0f, null, null);
            Check(result[0] == 11 && result[1] == 10, "lower tier took the help target first");
        });
        Test("incumbent reservations survive earlier contenders", () =>
        {
            F newcomer = Fighter(1, -1, Option(10, 5f, 100f), Option(11, 6f));
            F incumbent = Fighter(2, 10, Option(10, 5f, 0.01f));
            int[] result = Plan(0f, newcomer, incumbent);
            Check(result[0] == 11 && result[1] == 10, "contender stole a published incumbent");
        });
        Test("help grade noise does not churn an incumbent", () =>
        {
            var pressure = new Dictionary<int, float> { [30] = 6f };
            for (int pass = 0; pass < 100; pass++)
            {
                F f = Fighter(1, 10, Option(10, 5f, pass % 2 == 0 ? 0.01f : 50f, ally: 30),
                    Option(11, 5f, pass % 2 == 0 ? 50f : 0.01f, ally: 30));
                Check(Commit.Commit(new[] { f }, NoExternal, pressure, NoLone, pass * 0.31f, null, null)[0] == 10,
                    "same tier grade noise changed commitment");
            }
        });
        Test("twenty incumbents retain unique coverage under score and iteration noise", () =>
        {
            for (int pass = 0; pass < 100; pass++)
            {
                F[] team = Enumerable.Range(0, 20).Select(actor =>
                    Fighter(actor, 100 + actor, Enumerable.Range(0, 20).Select(enemy =>
                        Option(100 + enemy, 6f, ((actor * 37 + enemy * 13 + pass * 17) % 101) + 0.01f)).ToArray())).ToArray();
                if (pass % 2 != 0) Array.Reverse(team);
                int[] result = Plan(pass * 0.31f, team);
                Check(result.Distinct().Count() == 20, "stable twenty-agent frontage lost coverage");
                for (int i = 0; i < team.Length; i++)
                    Check(result[i] == 100 + team[i].Id, $"unnecessary switch at pass {pass}, actor {team[i].Id}");
            }
        });
        Test("short lived distant help suggestion does not replace an approach", () =>
        {
            var pressure = new Dictionary<int, float> { [30] = 6f };
            F f = Fighter(1, 10, Option(10), Option(11, 9f, ally: 30));
            Check(Commit.Commit(new[] { f }, NoExternal, pressure, NoLone, 0f, null, null)[0] == 10, "instant help switch");
            Check(Plan(0.4f, f)[0] == 10, "lost incumbent after help disappeared");
            Check(Commit.Commit(new[] { f }, NoExternal, pressure, NoLone, 0.7f, null, null)[0] == 10, "stale switch intent");
        });
        Test("one excess attacker can peel without abandoning the original enemy", () =>
        {
            F first = Fighter(1, 10, Option(10, 2f, 1f), Option(11, 3f));
            F second = Fighter(2, 10, Option(10, 2.5f, 1f), Option(11, 3f));
            Plan(0f, first, second);
            int[] result = Plan(1f, first, second);
            Check(result.Count(x => x == 10) == 1 && result.Count(x => x == 11) == 1, "peel lost coverage");
        });
        Test("far straggler joins the group fight instead of a distant isolated enemy", () =>
        {
            // user rule (BattleBoard staging): two far-apart stragglers must not
            // commit to each other across the map while a closer melee exists.
            // The straggler should join the group fight even as a pile-on.
            F stray = Fighter(9, -1, Option(1, 23f, 1.2f), Option(2, 11f, 0.9f), Option(3, 12f, 0.85f));
            F mate1 = Fighter(10, 2, Option(2, 2f)); mate1.Held = true;
            F mate2 = Fighter(11, 3, Option(3, 2f)); mate2.Held = true;
            var lone = new HashSet<int> { 1 };
            int[] picks = Commit.Commit(new[] { stray, mate1, mate2 }, NoExternal, NoPressure, lone, 0f, null, null);
            Check(picks[0] == 2 || picks[0] == 3,
                $"straggler ignored the group fight for a distant isolated enemy (picked {picks[0]})");
        });
        Test("very far straggler still joins the melee over a distant free straggler", () =>
        {
            // BattleBoard log case: #12 stood 17-33m from everything. The only
            // FREE enemy was the other straggler (far, isolated); the melee
            // enemies were all claimed. It must join the melee, not walk
            // across the map for the mirror straggler.
            F stray = Fighter(12, -1, Option(4, 33f, 1.2f), Option(2, 19f, 0.9f), Option(3, 20f, 0.85f));
            F mate1 = Fighter(10, 2, Option(2, 2f)); mate1.Held = true;
            F mate2 = Fighter(11, 3, Option(3, 2f)); mate2.Held = true;
            var lone = new HashSet<int> { 4 };
            int[] picks = Commit.Commit(new[] { stray, mate1, mate2 }, NoExternal, NoPressure, lone, 0f, null, null);
            Check(picks[0] == 2 || picks[0] == 3,
                $"far straggler hunted the mirror straggler across the map (picked {picks[0]})");
        });
        Test("close isolated enemy is still a valid target", () =>
        {
            // the 'by chance' case: two stragglers near each other should fight.
            F stray = Fighter(9, -1, Option(1, 6f, 1.2f), Option(2, 11f, 0.9f));
            F mate1 = Fighter(10, 2, Option(2, 2f)); mate1.Held = true;
            var lone = new HashSet<int> { 1 };
            int[] picks = Commit.Commit(new[] { stray, mate1 }, NoExternal, NoPressure, lone, 0f, null, null);
            Check(picks[0] == 1, $"close isolated enemy was not committed (picked {picks[0]})");
        });
        Test("distant enemy mass is still committable at approach", () =>
        {
            // battle-start regression guard: enemies clustered (not lone) far
            // away must still be picked, or nobody would ever advance.
            F a = Fighter(1, -1, Option(10, 25f, 1f), Option(11, 26f, 0.9f));
            int[] picks = Commit.Commit(new[] { a }, NoExternal, NoPressure, NoLone, 0f, null, null);
            Check(picks[0] == 10 || picks[0] == 11, $"approach commit broken (picked {picks[0]})");
        });
        Test("saturated victim with no alternative piles on", () =>
        {
            // user rule: the cap applies only when the fighter can fight
            // someone else. With enemy 10 the only fight left, a third
            // attacker joins the pile instead of holding back.
            F a = Fighter(1, 10, Option(10)); a.Held = true;
            F b = Fighter(2, 10, Option(10)); b.Held = true;
            F support = Fighter(3, -1, Option(10));
            Check(Plan(0f, a, b, support)[2] == 10, "third attacker idled with no alternative fight");
        });
        Test("cap still applies when a free alternative exists", () =>
        {
            F a = Fighter(1, 10, Option(10)); a.Held = true;
            F b = Fighter(2, 10, Option(10)); b.Held = true;
            F support = Fighter(3, -1, Option(10, 3f), Option(11, 1f));
            Check(Plan(0f, a, b, support)[2] == 11, "piled on despite a free enemy nearby");
        });
        Test("pile prefers the least saturated victim", () =>
        {
            F a = Fighter(1, 10, Option(10)); a.Held = true;
            F b = Fighter(2, 10, Option(10)); b.Held = true;
            F c = Fighter(3, 11, Option(11)); c.Held = true;
            // 10 has two attackers, 11 has one: the free fighter should join 11
            // through the normal share path, not pile onto 10.
            F support = Fighter(4, -1, Option(10, 3f), Option(11, 3f));
            Check(Plan(0f, a, b, c, support)[3] == 11, "joined the more saturated victim");
        });
        Test("blocked target without alternatives produces explicit HOLD", () =>
        {
            F f = Fighter(1, 10);
            f.CurrentBlocked = true;
            Check(Plan(0f, f)[0] == -2, "publisher would retain unreachable incumbent");
        });
        Test("temporary proposal requires a real attack opportunity", () =>
        {
            F f = Fighter(1, 10, Option(10, 2f), Option(11, 1.5f));
            var combat = Context(canAttack: false);
            int pick = Commit.Commit(new[] { f }, NoExternal, NoPressure, NoLone, 0f, combat, null)[0];
            Check(pick == 10, "blocking alone triggered a target switch");
        });
        Test("temporary hit returns once and waits for its cooldown", () =>
        {
            var combat = Context();
            F f = Fighter(1, 10, Option(10, 2f), Option(11, 1.5f));
            Commit.Commit(new[] { f }, NoExternal, NoPressure, NoLone, 0f, combat, null);
            Check(Commit.TemporaryAttempts == 0 && !Commit.WantsTemporaryQuick(1, 11),
                "a proposal was counted as a published switch");
            Commit.ConfirmPublished(1, 11, 0f);
            Commit.ConfirmPublished(1, 11, 0.1f);
            Check(Commit.TemporaryAttempts == 1 && Commit.WantsTemporaryQuick(1, 11), "published switch did not get a quick opening");
            Commit.MarkTemporaryQuickStarted(1, 11);
            Check(!Commit.WantsTemporaryQuick(1, 11), "the same window offered another quick opening");
            Check(!Commit.RecordTemporaryHit(1, 10) && Commit.RecordTemporaryHit(1, 11)
                && !Commit.RecordTemporaryHit(1, 11) && Commit.TemporarySuccesses == 1,
                "success did not count exactly once for a hit on the alternate");
            f.Current = 11;
            Check(Commit.Commit(new[] { f }, NoExternal, NoPressure, NoLone, 0.4f, combat,
                (actor, target, since) => target == 11)[0] == 10, "hit did not finish the temporary attack");
            Commit.ConfirmPublished(1, 10, 0.4f);
            f.Current = 10;
            Check(Commit.Commit(new[] { f }, NoExternal, NoPressure, NoLone, 1f, combat, null)[0] == 10,
                "temporary hit immediately retriggered a switch");
        });
        Test("temporary expiry lets an existing swing finish without a new switch", () =>
        {
            var combat = Context();
            F f = Fighter(1, 10, Option(10, 2f), Option(11, 1.5f));
            Commit.Commit(new[] { f }, NoExternal, NoPressure, NoLone, 0f, combat, null);
            Commit.ConfirmPublished(1, 11, 0f);
            f.Current = 11;
            f.Held = true;
            Check(Commit.Commit(new[] { f }, NoExternal, NoPressure, NoLone, 3f, combat, null)[0] == 11,
                "expiry retargeted an existing swing");
            f.Held = false;
            Check(Commit.Commit(new[] { f }, NoExternal, NoPressure, NoLone, 3.3f, combat, null)[0] == 10,
                "temporary attack did not return after the swing");
        });
        Test("temporary switch starts its window only after accepted publication", () =>
        {
            var combat = Context();
            F f = Fighter(1, 10, Option(10, 2f), Option(11, 1.5f));
            Check(Commit.Commit(new[] { f }, NoExternal, NoPressure, NoLone, 0f, combat, null)[0] == 11, "no proposal");
            Check(!Commit.IsTemporaryTarget(1, 11), "unpublished proposal started movement");
            Commit.ConfirmPublished(1, 11, 1f);
            Check(Commit.IsTemporaryTarget(1, 11), "accepted temp not exposed to movement");
            f.Current = 11;
            Check(Commit.Commit(new[] { f }, NoExternal, NoPressure, NoLone, 3f, combat, null)[0] == 11,
                "window measured from proposal rather than publication");
            Check(Commit.Commit(new[] { f }, NoExternal, NoPressure, NoLone, 3.6f, combat, null)[0] == 10,
                "expired temporary attack did not return");
            Commit.ConfirmPublished(1, 10, 3.6f);
            Check(!Commit.IsTemporaryTarget(1, 10), "return to primary triggered temporary dart");
        });
        Test("failed publication cannot leave a ghost temporary attack", () =>
        {
            var combat = Context();
            F f = Fighter(1, 10, Option(10, 2f), Option(11, 1.5f));
            Commit.Commit(new[] { f }, NoExternal, NoPressure, NoLone, 0f, combat, null);
            Commit.ConfirmPublished(1, 10, 0f);
            Check(!Commit.IsTemporaryTarget(1, 11), "rejected proposal stayed active");
            Check(Commit.Commit(new[] { f }, NoExternal, NoPressure, NoLone, 0.3f, combat, null)[0] == 10,
                "rejected proposal bypassed retry cooldown");
        });
        Test("primary remains reserved until the return is actually published", () =>
        {
            var combat = Context();
            F f = Fighter(1, 10, Option(10, 2f), Option(11, 1.5f));
            Commit.Commit(new[] { f }, NoExternal, NoPressure, NoLone, 0f, combat, null);
            Commit.ConfirmPublished(1, 11, 0f);
            f.Current = 11;
            F other = Fighter(2, -1, Option(10, 2f), Option(12, 3f));
            int[] result = Commit.Commit(new[] { f, other }, NoExternal, NoPressure, NoLone, 3f, combat, null);
            Check(result[0] == 10 && result[1] == 12, "primary was exposed during return");
            Commit.ConfirmPublished(1, 11, 3f);
            Check(Commit.Commit(new[] { f }, NoExternal, NoPressure, NoLone, 3.3f, combat, null)[0] == 10,
                "failed return was forgotten");
        });
        Test("temporary primary reservation is not counted twice after return", () =>
        {
            var combat = Context();
            F f = Fighter(1, 10, Option(10, 2f), Option(11, 1.5f));
            Commit.Commit(new[] { f }, NoExternal, NoPressure, NoLone, 0f, combat, null);
            Commit.ConfirmPublished(1, 11, 0f);
            f.Current = 11;
            F other = Fighter(2, -1, Option(10, 2f));
            int[] result = Commit.Commit(new[] { f, other }, NoExternal, NoPressure, NoLone, 3f, combat, null);
            Check(result[0] == 10 && result[1] == 10, "one returning attacker looked like a two-attacker pile");
        });
        Test("temporary switch reserves its alternate during the same pass", () =>
        {
            var combat = Context();
            F a = Fighter(1, 10, Option(10, 2f), Option(11, 1.5f));
            F b = Fighter(2, 12, Option(12, 2f), Option(11, 1.5f));
            F c = Fighter(3, 13, Option(13, 2f), Option(11, 1.5f));
            combat.HoldsBlock = id => id != 11;
            int[] result = Commit.Commit(new[] { a, b, c }, NoExternal, NoPressure, NoLone, 0f, combat, null);
            Check(result.Count(x => x == 11) <= 2, "temporary picks created a three-attacker pile");
        });
        Test("array iteration order does not choose different targets", () =>
        {
            F a = Fighter(1, -1, Option(10, 5f, 2f), Option(11, 5f));
            F b = Fighter(2, -1, Option(10, 5f, 2f), Option(11, 5f));
            int[] forward = Plan(0f, a, b);
            Commit.Reset();
            int[] reverse = Plan(0f, b, a);
            Check(forward[0] == reverse[1] && forward[1] == reverse[0], "input order changed arbitration");
        });
        Test("the line meets end to end and never crosses its own matchups", () =>
        {
            var plan = Fight(Row(1, 1, 0f, 0f, 4, 1.15f).Concat(Row(11, 2, 3f, 2f, 4, 1.15f)).ToArray());
            int previous = 0;
            for (int id = 1; id <= 4; id++)
            {
                Check(plan.TryGetOrder(id, out var order) && order.Station.Active, $"#{id} has no line slot");
                Check(order.Station.Assigned > previous, "matchups crossed or doubled in an even fight");
                previous = order.Station.Assigned;
                Check(order.Station.Slot.Y > (id - 1) * 1.15f + 0.5f, $"#{id} did not slide toward the enemy flank");
            }
        });
        Test("surplus fighters double up without leaving an opponent free", () =>
        {
            var plan = Fight(Row(1, 1, 0f, 0f, 5, 1.15f).Concat(Row(11, 2, 3f, 0.9f, 3, 1.15f)).ToArray());
            var taken = new List<int>();
            for (int id = 1; id <= 5; id++)
                if (plan.TryGetOrder(id, out var order)) taken.Add(order.Station.Assigned);
            Check(taken.Distinct().Count() == 3 && taken.SequenceEqual(taken.OrderBy(x => x)), "uneven line left a gap or crossed");
        });
        Test("an uneven line is spread over the enemy line before the two meet", () =>
        {
            // Eight against five, still nine metres apart.
            var plan = Fight(Row(1, 1, 0f, 0f, 8, 1.2f).Concat(Row(11, 2, 9f, 2f, 5, 1.2f)).ToArray());
            var covered = new HashSet<int>();
            for (int id = 1; id <= 8; id++)
            {
                Check(plan.TryGetOrder(id, out var order) && order.Station.Active, $"#{id} was not placed during the approach");
                covered.Add(order.Station.Assigned);
                float enemyAcross = 2f + (order.Station.Assigned - 11) * 1.2f;
                Check(Math.Abs(order.Station.Slot.Y - enemyAcross) < 2.4f, $"#{id} was placed with nobody in front of him");
                Check(order.Station.Slot.X > 0.5f, $"#{id} did not advance on his place");
            }
            Check(covered.Count == 5, "an opponent was left without anybody");
        });
        Test("a fight behind the enemy front is not chased out of the line", () =>
        {
            var station = new ManagedBattleLine.Station(ManagedBattleLine.Mode.Line, default, new Tactics.Point(1f, 0f));
            var goal = station.FightPoint(default, new Tactics.Point(8f, 0f), 1.55f, 1.2f);
            Check(goal.Length < 0.01f, "the fighter left his slot after a distant enemy");
            var near = station.FightPoint(default, new Tactics.Point(2.2f, 0.3f), 1.55f, 1.2f);
            Check(near.X > 0.5f && near.X <= 1.11f && Math.Abs(near.Y) <= 0.81f, "the step for a reachable enemy broke the leash");
        });
        Test("a blocked step goes around a teammate or waits, never shoves", () =>
        {
            var plan = new Groups();
            var ahead = new Tactics.Point(1f, 0f);
            var mate = new[] { new Tactics.Point(0.8f, 0f) };
            var step = plan.KeepClearOfFights(1, default, ahead, 1f, _ => true, mate);
            Check(step.Length > 0.9f && (mate[0] - step * 0.7f).Length >= 0.72f, "the step pushed into a teammate");
            Check(plan.KeepClearOfFights(1, default, ahead, 1f, _ => false, mate).Length == 0f, "a boxed fighter shoved through");
            Check((plan.KeepClearOfFights(1, default, ahead * -1f, 1f, _ => true, mate) - ahead * -1f).Length < 0.01f,
                "stepping away was treated as shoving");
        });
        Test("a route through a fighting pair is not a fit", () =>
        {
            var plan = Fight(new Groups.Unit(1, 1, default, 1.55f),
                new Groups.Unit(2, 1, new Tactics.Point(2.5f, -0.75f), 1.55f, 12),
                new Groups.Unit(12, 2, new Tactics.Point(2.5f, 0.75f), 1.55f, 2),
                new Groups.Unit(13, 2, new Tactics.Point(5f, 0f), 1.55f));
            Check(plan.LineFit(1, 13) == -1, "targeting would run between two fighting agents");
        });
        Test("a lone fighter joins a friend who is fighting instead of starting a lost duel", () =>
        {
            var plan = Fight(new Groups.Unit(1, 1, default, 1.55f),
                new Groups.Unit(2, 1, new Tactics.Point(4f, 6f), 1.55f, 12),
                new Groups.Unit(12, 2, new Tactics.Point(5.3f, 6f), 1.55f, 2),
                new Groups.Unit(13, 2, new Tactics.Point(7f, 0f), 1.55f),
                new Groups.Unit(14, 2, new Tactics.Point(7f, 1.2f), 1.55f));
            Check(plan.TryGetOrder(1, out var order) && order.Station.Mode == ManagedBattleLine.Mode.Regroup
                && (order.Station.Slot - new Tactics.Point(4f, 6f)).Length < 1.3f, "the straggler did not head to his friend's side");
        });
        Test("a baited fighter gives ground for a moment but not without end", () =>
        {
            var plan = new Groups();
            var front = new Tactics.Frontline();
            int backing = 0, samples = 0;
            for (int pass = 0; pass < 100; pass++)
            {
                var units = Row(1, 1, 0f, 0f, 3, 1.15f, pass % 2 == 0).Concat(Row(11, 2, 1.3f, 0f, 3, 1.15f)).ToList();
                Refresh(plan, front, units, pass * 0.3f);
                plan.TryGetOrder(2, out var order);
                if (order.Station.Mode == ManagedBattleLine.Mode.Backing) backing++;
                samples++;
            }
            Check(backing > 0 && backing < samples / 3, $"fallback ran {backing}/{samples} passes");
        });
        Test("refreshing the line does not move the retreat endpoint back again", () =>
        {
            var plan = new Groups();
            var front = new Tactics.Frontline();
            for (int pass = 0; pass < 100; pass++)
            {
                float now = pass * 0.3f;
                var units = Row(1, 1, 0f, 0f, 3, 1.15f, pass % 2 == 0).Concat(Row(11, 2, 1.3f, 0f, 3, 1.15f)).ToList();
                Refresh(plan, front, units, now);
                if (!plan.TryGetOrder(2, out var start) || start.Station.Mode != ManagedBattleLine.Mode.Backing) continue;
                var actor = units[1];
                var moved = actor.Position - start.Station.Forward * 0.45f;
                units[1] = new Groups.Unit(actor.Id, actor.Team, moved, actor.Reach, actor.Target);
                Refresh(plan, front, units, now + 0.3f);
                Check(plan.TryGetOrder(2, out var next) && next.Station.Mode == ManagedBattleLine.Mode.Backing
                    && Tactics.Point.Dot(next.Station.Slot - start.Station.Slot, start.Station.Forward) > -0.12f,
                    "the retreat endpoint followed the fighter backward");
                return;
            }
            throw new Exception("the fixture did not trigger a retreat");
        });
        Test("an enemy at the back flags exposure without imposing a blind formation step", () =>
        {
            var self = default(Tactics.Point);
            var target = new Tactics.Point(1.3f, 0f);
            var threat = new Tactics.Point(-1.3f, 0f);
            var plan = Fight(new Groups.Unit(1, 1, self, 1.55f, 11), new Groups.Unit(11, 2, target, 1.55f, 1),
                new Groups.Unit(12, 2, threat, 1.55f, 1));
            Check(plan.TryGetOrder(1, out var order) && order.Station.Mode == ManagedBattleLine.Mode.Exposed, "the exposed back was ignored");
            var keeper = new ManagedBattleLine.Keeper();
            Check(keeper.Step(order.Station, 0f, 1, self, target, true, 1.55f, out _, out _).Length < 0.01f,
                "formation dictated a step rather than letting the local map find one");
        });
        Console.WriteLine($"{_passed} suggestion/commitment regressions passed.");
        return 0;
    }

    private static IEnumerable<Groups.Unit> Row(int first, int team, float x, float y, int count, float gap, bool shaken = false)
        => Enumerable.Range(0, count).Select(i => new Groups.Unit(first + i, team, new Tactics.Point(x, y + i * gap),
            1.55f, -1, true, shaken));

    private static void Refresh(Groups plan, Tactics.Frontline front, List<Groups.Unit> units, float now)
    {
        front.Update(units.Select(u => new Tactics.Body(u.Id, u.Team, u.Position.X, u.Position.Y)).ToList(), now);
        plan.Update(units, front, now);
    }

    private static Groups Fight(params Groups.Unit[] units)
    {
        var plan = new Groups();
        Refresh(plan, new Tactics.Frontline(), units.ToList(), 0f);
        return plan;
    }

    private static Commit.CombatContext Context(bool canAttack = true)
        => new Commit.CombatContext { IsLive = id => id >= 0, HoldsBlock = id => id == 10,
            CanAttack = (actor, target) => canAttack, Log = _ => { } };
}
