using System;
using System.Collections.Generic;
using System.Linq;
using CombatAI;
using C = CombatAI.ManagedChargeTargetPlanner.Candidate;
using F = CombatAI.ManagedChargeTargetPlanner.Fighter;
using Commit = CombatAI.ManagedSuggestCommit;
using Tactics = CombatAI.ManagedGroupTactics;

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
        Test("distant mutual intent permits a sustained better approach", () =>
        {
            F f = Fighter(1, 10, Option(10, 17f, 0.01f, true), Option(11, 5f, 1f));
            f.CurrentIncoming = true;
            Check(Plan(0f, f)[0] == 10, "ordinary changes must settle");
            Check(Plan(1f, f)[0] == 11, "17m mutual intent became a permanent combat lock");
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
            var scan = Tactics.CombatFacing(target, front, pressure, default, attacking: false, closingIn: true);
            Check(scan.X < -0.25f && Tactics.Point.Dot(scan, target) > 0.8f, "free look lost either threat or matchup");
            Check(Tactics.CombatFacing(target, front, pressure, guard, true, true).Y == 1f, "guard pulled attack off target");
            Check(Tactics.CombatFacing(target, front, pressure, guard, false, true).X == guard.X, "defender ignored the guard");
            Check(Tactics.CombatFacing(target, front, default, default, false, false).X == 1f, "advance turned off the front");
            Check(Tactics.CombatFacing(default, front, pressure, guard, true, true).Length == 0f,
                "missing commitment turned an in-flight swing toward a different enemy");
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
                new Tactics.Body(1, 1, 0, 0), new Tactics.Body(2, 1, 0, 6), new Tactics.Body(3, 1, 0, 12),
                new Tactics.Body(4, 1, 0, 18), new Tactics.Body(5, 1, 6, 0), new Tactics.Body(6, 1, 14, 5.2f),
                new Tactics.Body(7, 2, 1.2f, 20)
            };
            front.Update(bodies, 0f);
            var line = front.Frames[6];
            Check(line.Rejoining, "fixture did not enter rejoin");
            var oldGoal = line.Forward * (line.Depth - 0.8f) + line.Lateral * line.Side;
            Check(bodies.Take(5).Min(b => (oldGoal - b.Position).Length) > 3.5f,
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
        Test("occupied frontage produces explicit HOLD", () =>
        {
            F a = Fighter(1, 10, Option(10)); a.Held = true;
            F b = Fighter(2, 10, Option(10)); b.Held = true;
            F support = Fighter(3, -1, Option(10));
            Check(Plan(0f, a, b, support)[2] == -2, "third attacker piled on");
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
            Commit.ConfirmPublished(1, 11, 0f);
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
        Console.WriteLine($"{_passed} suggestion/commitment regressions passed.");
        return 0;
    }

    private static Commit.CombatContext Context(bool canAttack = true)
        => new Commit.CombatContext { IsLive = id => id >= 0, HoldsBlock = id => id == 10,
            CanAttack = (actor, target) => canAttack, Log = _ => { } };
}
