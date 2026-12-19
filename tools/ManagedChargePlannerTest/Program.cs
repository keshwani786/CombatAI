using System;
using System.Collections.Generic;
using System.Linq;
using CombatAI;
using F = CombatAI.ManagedChargeTargetPlanner.Fighter;
using C = CombatAI.ManagedChargeTargetPlanner.Candidate;

static class Program
{
    static int _passed;
    static void Check(bool v, string m) { if (!v) throw new Exception(m); }
    static void Run(string n, Action a) { a(); _passed++; Console.WriteLine("PASS " + n); }
    static C Opt(int id, float grade, bool incoming = true, float front = 1f, float dist = 1f) => new C(id, grade, dist, front, incoming);
    static int[] Plan(params F[] fighters) => ManagedChargeTargetPlanner.Plan(fighters, new Dictionary<int, int>());
    static F Fighter(int id, int current, params C[] options) => new F { Id = id, Current = current, Options = options };
    static F Pf(int id, int current, params C[] options) => new F { Id = id, Current = current, CurrentInMeleeFront = true, Options = options };
    static F JF(int id, int team, int current, params C[] options) => new F { Id = id, Team = team, Current = current, Options = options };
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "suggest") return SuggestionTests.Run();
        if (args.Length > 0 && args[0] == "dbg")
        {

            var mem = new ManagedChargeTargetPlanner.SwapMemory();
            var crossed = new[]
            {
                Fighter(1, 10, Opt(10, 1.0f, incoming: false, dist: 2.7f), Opt(11, 1.15f, incoming: false)),
                Fighter(2, 11, Opt(11, 1.0f, incoming: false, dist: 2.7f), Opt(10, 1.15f, incoming: false))
            };
            var first = ManagedChargeTargetPlanner.Plan(crossed, new Dictionary<int, int>(), mem, 0f);
            Console.WriteLine($"dbg first={first[0]},{first[1]} cooling@0.5={mem.Cooling(1,2,0.5f)} locked@0.5={mem.ExchangeLocked(1,0.5f)}");
            var reversed = new[]
            {
                Fighter(1, 11, Opt(11, 1.0f, incoming: false, dist: 2.7f), Opt(10, 1.15f, incoming: false)),
                Fighter(2, 10, Opt(10, 1.0f, incoming: false, dist: 2.7f), Opt(11, 1.15f, incoming: false))
            };
            var during = ManagedChargeTargetPlanner.Plan(reversed, new Dictionary<int, int>(), mem, 0.5f);
            Console.WriteLine($"dbg during={during[0]},{during[1]}");
            return 0;
        }
        if (args.Length > 0 && args[0] == "sim") return Sim.Run();
        if (args.Length > 0 && args[0] == "replay") return Replay.Run(args);
        Run("straight lane choices keep", () =>
        {
            var fs = new[] { Fighter(1, 10, Opt(10, 2f), Opt(11, 1.5f)), Fighter(2, 11, Opt(11, 2f), Opt(10, 1.5f)) };
            var picks = ManagedChargeTargetPlanner.Plan(fs, new Dictionary<int, int>());
            Check(picks[0] == 10 && picks[1] == 11, $"straight picks {picks[0]},{picks[1]}");
        });
        Run("crossed pair resolves in one team plan", () =>
        {
            var fs = new[]
            {
                Fighter(1, 10, Opt(10, 1.00f, dist: 2.7f), Opt(11, 1.15f)),
                Fighter(2, 11, Opt(11, 1.00f, dist: 2.7f), Opt(10, 1.15f))
            };
            var picks = ManagedChargeTargetPlanner.Plan(fs, new Dictionary<int, int>());
            Check(picks[0] == 11 && picks[1] == 10, $"crossed picks {picks[0]},{picks[1]}");
        });
        Run("exactly two on one victim peels only one", () =>
        {
            var fs = new[]
            {
                Fighter(1, 10, Opt(10, 2f), Opt(12, 1f)),
                Fighter(2, 10, Opt(10, 2f), Opt(12, 1f))
            };
            var picks = ManagedChargeTargetPlanner.Plan(fs, new Dictionary<int, int>());
            Check((picks[0] == 12 && picks[1] == 10) || (picks[0] == 10 && picks[1] == 12), $"unexpected {picks[0]},{picks[1]}");
            Check(picks[0] != picks[1], "both peeled");
        });
        Run("projected double-up peels exactly one incoming threat", () =>
        {
            var fs = new[]
            {
                Fighter(1, 20, Opt(10, 2f), Opt(12, 1f)),
                Fighter(2, 21, Opt(10, 2f), Opt(12, 1f))
            };
            var picks = ManagedChargeTargetPlanner.Plan(fs, new Dictionary<int, int>());
            Check((picks[0] == 12 && picks[1] == 10) || (picks[0] == 10 && picks[1] == 12), $"projected peel {picks[0]},{picks[1]}");
        });
        Run("external coverage excludes free alternative", () =>
        {
            var fs = new[]
            {
                Fighter(1, 20, Opt(10, 2f), Opt(12, 1f)),
                Fighter(2, 21, Opt(10, 2f), Opt(12, 1f))
            };
            var picks = ManagedChargeTargetPlanner.Plan(fs, new Dictionary<int, int> { [12] = 1 });
            Check(picks[0] == 10 && picks[1] == 10, $"covered picks {picks[0]},{picks[1]}");
        });
        // Initial assignment spreads even when the free opponent is not a threat.
        Run("initial assignment spreads onto non-threatening free enemy", () =>
        {
            var fs = new[]
            {
                Fighter(1, 20, Opt(10, 2f), Opt(12, 1f, incoming: false)),
                Fighter(2, 21, Opt(10, 2f), Opt(12, 1f, incoming: false))
            };
            var picks = ManagedChargeTargetPlanner.Plan(fs, new Dictionary<int, int>());
            Check(picks[0] != picks[1], $"not unique {picks[0]},{picks[1]}");
            Check((picks[0] == 10 && picks[1] == 12) || (picks[0] == 12 && picks[1] == 10),
                $"unexpected spread {picks[0]},{picks[1]}");
        });
        Run("active 2v1 retains one and prefers incoming peeler", () =>
        {
            var fs = new[]
            {
                Fighter(1, 10, Opt(11, 2f), Opt(10, 1f)),
                Fighter(2, 10, Opt(12, 2f, incoming: false), Opt(10, 1f))
            };
            var picks = ManagedChargeTargetPlanner.Plan(fs, new Dictionary<int, int>());
            Check(picks[0] == 11 && picks[1] == 10, $"active retention {picks[0]},{picks[1]}");
        });
        Run("disputed bilateral improving swap commits both", () =>
        {
            var fs = new[]
            {
                Fighter(1, 10, Opt(11, 2.0f), Opt(10, 1.0f, dist: 2.7f)),
                Fighter(2, 11, Opt(10, 1.3f), Opt(11, 1.0f, dist: 2.7f))
            };
            var picks = ManagedChargeTargetPlanner.Plan(fs, new Dictionary<int, int>());
            Check(picks[0] == 11 && picks[1] == 10, $"disputed bilateral {picks[0]},{picks[1]}");
        });
        Run("two protected simultaneous joins both stay in either order", () =>
        {
            var a = Pf(1, 10, Opt(200, 2f), Opt(10, 1f));
            var b = Pf(2, 20, Opt(200, 2f), Opt(20, 1f));
            var picks = ManagedChargeTargetPlanner.Plan(new[] { a, b }, new Dictionary<int, int>());
            Check(picks[0] == 10 && picks[1] == 20, $"protected simultaneous {picks[0]},{picks[1]}");
            var reverse = ManagedChargeTargetPlanner.Plan(new[] { b, a }, new Dictionary<int, int>());
            Check(reverse[0] == 20 && reverse[1] == 10, $"reverse simultaneous {reverse[0]},{reverse[1]}");
        });
        Run("protected incumbent will not join currently claimed target", () =>
        {
            var fs = new[]
            {
                Pf(1, 10, Opt(11, 2f), Opt(10, 1f)),
                Fighter(2, 11, Opt(30, 2f), Opt(11, 1f))
            };
            var picks = ManagedChargeTargetPlanner.Plan(fs, new Dictionary<int, int>());
            Check(picks[0] == 10 && picks[1] == 30, $"claimed join {picks[0]},{picks[1]}");
        });
        Run("protected incumbent will not join externally claimed target", () =>
        {
            var fs = new[] { Pf(1, 10, Opt(11, 2f), Opt(10, 1f)) };
            var picks = ManagedChargeTargetPlanner.Plan(fs, new Dictionary<int, int> { [11] = 1 });
            Check(picks[0] == 10, $"external claimed join {picks[0]}");
        });
        Run("protected actor does not join unprotected actor new target", () =>
        {
            var fs = new[]
            {
                Pf(1, 10, Opt(200, 2f), Opt(10, 1f)),
                Fighter(2, 20, Opt(200, 2f), Opt(20, 1f))
            };
            var picks = ManagedChargeTargetPlanner.Plan(fs, new Dictionary<int, int>());
            Check(picks[0] == 10 && picks[1] == 200, $"unprotected destination {picks[0]},{picks[1]}");
        });
        Run("lone reachable uncovered protected switch allowed", () =>
        {
            var fs = new[] { Pf(1, 10, Opt(200, 2f), Opt(10, 1f)) };
            var picks = ManagedChargeTargetPlanner.Plan(fs, new Dictionary<int, int>());
            Check(picks[0] == 200, $"uncovered switch {picks[0]}");
        });
        Run("protected active 2v1 still peels exactly one incoming", () =>
        {
            var fs = new[]
            {
                Pf(1, 10, Opt(11, 2f), Opt(10, 1f)),
                Pf(2, 10, Opt(12, 2f, incoming: false), Opt(10, 1f))
            };
            var picks = ManagedChargeTargetPlanner.Plan(fs, new Dictionary<int, int>());
            Check(picks[0] == 11 && picks[1] == 10, $"protected active peel {picks[0]},{picks[1]}");
        });
        Run("protected crossed coordinated swap remains exempt", () =>
        {
            var fs = new[]
            {
                Pf(1, 10, Opt(11, 2f), Opt(10, 1f, front: -0.5f)),
                Pf(2, 11, Opt(10, 2f), Opt(11, 1f, front: -0.5f))
            };
            var picks = ManagedChargeTargetPlanner.Plan(fs, new Dictionary<int, int>());
            Check(picks[0] == 11 && picks[1] == 10, $"protected swap {picks[0]},{picks[1]}");
        });
        Run("veto cascade restores downstream incumbent claim", () =>
        {
            var fs = new[]
            {
                Pf(1, 10, Opt(30, 3f), Opt(10, 1f)),
                Pf(2, 20, Opt(10, 2f), Opt(20, 1f)),
                Pf(3, 40, Opt(30, 2f), Opt(40, 1f))
            };
            var picks = ManagedChargeTargetPlanner.Plan(fs, new Dictionary<int, int>());
            Check(picks[0] == 10 && picks[1] == 20 && picks[2] == 40, $"cascade {picks[0]},{picks[1]},{picks[2]}");
        });
        Run("held attack stays", () =>
        {
            var fs = new[] { new F { Id = 1, Current = 10, Held = true, Options = new[] { Opt(11, 9f), Opt(10, 1f) } } };
            Check(ManagedChargeTargetPlanner.Plan(fs, new Dictionary<int, int>())[0] == 10, "held changed");
        });
        Run("empty unreachable options yields native", () =>
        {
            var fs = new[] { Fighter(1, -1) };
            Check(ManagedChargeTargetPlanner.Plan(fs, new Dictionary<int, int>())[0] == -1, "empty assigned");
        });
        Run("grade front and incumbent factors", () =>
        {
            float front = ManagedChargeTargetPlanner.Grade(1f, 1f, 1f, false);
            float diagonal = ManagedChargeTargetPlanner.Grade(1f, 1f, 0.4f, false);
            float incumbent = ManagedChargeTargetPlanner.Grade(1f, 1f, 0.4f, true);
            Check(front > diagonal, "front did not dominate diagonal");
            Check(incumbent > diagonal && incumbent < diagonal * 1.2f, "incumbent multiplier not moderate");
        });

        // ---- greedy unique assignment ----
        Run("fight-start identical preferences still assign unique targets", () =>
        {
            var fs = new[]
            {
                Fighter(1, -1, Opt(10, 2f), Opt(11, 1.5f)),
                Fighter(2, -1, Opt(10, 2f), Opt(11, 1.5f))
            };
            var picks = ManagedChargeTargetPlanner.Plan(fs, new Dictionary<int, int>());
            Check(picks[0] != picks[1], $"fight-start double-up {picks[0]},{picks[1]}");
            Check((picks[0] == 10 && picks[1] == 11) || (picks[0] == 11 && picks[1] == 10),
                $"unexpected unique {picks[0]},{picks[1]}");
        });
        Run("outnumbered fallback shares deliberately", () =>
        {
            var fs = new[]
            {
                Fighter(1, -1, Opt(10, 2f), Opt(11, 1f)),
                Fighter(2, -1, Opt(10, 2f), Opt(11, 1f)),
                Fighter(3, -1, Opt(10, 2f), Opt(11, 1f))
            };
            var picks = ManagedChargeTargetPlanner.Plan(fs, new Dictionary<int, int>());
            var counts = new Dictionary<int, int>();
            foreach (int p in picks) counts[p] = counts.TryGetValue(p, out int c) ? c + 1 : 1;
            Check(counts.Count == 2 && counts.Values.Max() == 2, $"outnumbered spread {string.Join(",", picks)}");
        });
        Run("strongly preferred contested spread beats weak individual picks", () =>
        {
            // f1 strongly wants 10, f2 is nearly indifferent: f1 should win 10.
            var fs = new[]
            {
                Fighter(1, -1, Opt(10, 3f), Opt(11, 0.5f)),
                Fighter(2, -1, Opt(10, 1.1f), Opt(11, 1.0f))
            };
            var picks = ManagedChargeTargetPlanner.Plan(fs, new Dictionary<int, int>());
            Check(picks[0] == 10 && picks[1] == 11, $"contested quality {picks[0]},{picks[1]}");
        });

        // ---- write-hold hysteresis ----
        Run("write hold blocks switch inside window", () =>
        {
            var f = Fighter(1, 10, Opt(11, 2f), Opt(10, 1f));
            f.HoldTarget = 10; f.HoldAge = 0.5f;
            Check(ManagedChargeTargetPlanner.Plan(new[] { f }, new Dictionary<int, int>())[0] == 10, "hold broken inside window");
        });
        Run("write hold expiry allows switch", () =>
        {
            var f = Fighter(1, 10, Opt(11, 2f), Opt(10, 1f));
            f.HoldTarget = 10; f.HoldAge = 2.0f;
            Check(ManagedChargeTargetPlanner.Plan(new[] { f }, new Dictionary<int, int>())[0] == 11, "expired hold still blocking");
        });
        Run("hold does not apply when current differs from written target", () =>
        {
            var f = Fighter(1, 10, Opt(11, 2f), Opt(10, 1f));
            f.HoldTarget = 99; f.HoldAge = 0.5f;
            Check(ManagedChargeTargetPlanner.Plan(new[] { f }, new Dictionary<int, int>())[0] == 11, "stale hold applied");
        });
        Run("strong coordinated exchange waits out the initial settle time but not the full hold", () =>
        {
            var a = Fighter(1, 10, Opt(10, 1.0f, dist: 3f), Opt(11, 1.15f, incoming: false));
            a.HoldTarget = 10; a.HoldAge = 0.3f;
            var b = Fighter(2, 11, Opt(11, 1.0f, dist: 3f), Opt(10, 1.15f, incoming: false));
            var picks = ManagedChargeTargetPlanner.Plan(new[] { a, b }, new Dictionary<int, int>());
            Check(picks[0] == 10 && picks[1] == 11, $"swap broke hold {picks[0]},{picks[1]}");
            a.HoldAge = 0.6f;
            Check(Plan(a, b).SequenceEqual(new[] { 11, 10 }), "long soft hold blocked a clear exchange");
        });

        // ---- swap cooldown memory ----
        Run("swap cooldown blocks immediate reversal then expires", () =>
        {
            var memory = new ManagedChargeTargetPlanner.SwapMemory();
            var crossed = new[]
            {
                Fighter(1, 10, Opt(10, 1.0f, incoming: false, dist: 2.7f), Opt(11, 1.15f, incoming: false)),
                Fighter(2, 11, Opt(11, 1.0f, incoming: false, dist: 2.7f), Opt(10, 1.15f, incoming: false))
            };
            var first = ManagedChargeTargetPlanner.Plan(crossed, new Dictionary<int, int>(), memory, 0f);
            Check(first[0] == 11 && first[1] == 10, $"initial swap {first[0]},{first[1]}");
            // Geometry is now mirrored: both fighters would improve by swapping
            // back. Inside the cooldown the reversal must not trigger.
            var reversed = new[]
            {
                Fighter(1, 11, Opt(11, 1.0f, incoming: false, dist: 2.7f), Opt(10, 1.15f, incoming: false)),
                Fighter(2, 10, Opt(10, 1.0f, incoming: false, dist: 2.7f), Opt(11, 1.15f, incoming: false))
            };
            var duringCooldown = ManagedChargeTargetPlanner.Plan(reversed, new Dictionary<int, int>(), memory, 0.5f);
            Check(duringCooldown[0] == 11 && duringCooldown[1] == 10, $"cooldown reversal {duringCooldown[0]},{duringCooldown[1]}");
            // The per-fighter exchange lock (4 s) now outlives the pair cooldown.
            var stillLocked = ManagedChargeTargetPlanner.Plan(reversed, new Dictionary<int, int>(), memory, 2.0f);
            Check(stillLocked[0] == 11 && stillLocked[1] == 10, $"exchange lock missed {stillLocked[0]},{stillLocked[1]}");
            var afterCooldown = ManagedChargeTargetPlanner.Plan(reversed, new Dictionary<int, int>(), memory, 4.5f);
            Check(afterCooldown[0] == 10 && afterCooldown[1] == 11, $"post-lock swap {afterCooldown[0]},{afterCooldown[1]}");
        });
        // ---- mutual self-defence pairing (no per-fighter fallback) ----
        Run("an attacker and its target are paired onto each other at 15 m", () =>
        {
            var a = JF(1, 1, 10, Opt(10, 1f, incoming: false, dist: 3f), Opt(11, 1f, incoming: true, dist: 12f));
            var b = JF(11, 2, 1, Opt(1, 1f, incoming: true, dist: 12f), Opt(12, 1f, incoming: false, dist: 3f));
            var plans = ManagedChargeTargetPlanner.PlanJoint(new[] { a, b }, new Dictionary<int, Dictionary<int, int>>(), null, 0f);
            Check(plans.Count == 1 && plans[0].AllIds.Length == 2, $"not paired: {plans.Count}");
            Check(a.JointPick == 11 && b.JointPick == 1, $"pair targets {a.JointPick},{b.JointPick}");
        });
        Run("no pairing when the attacker cannot reciprocate", () =>
        {
            var a = JF(1, 1, 10, Opt(10, 1f, incoming: false, dist: 3f), Opt(11, 1f, incoming: true, dist: 2f));
            var b = JF(11, 2, 1, Opt(12, 1f, incoming: false, dist: 3f));
            ManagedChargeTargetPlanner.PlanJoint(new[] { a, b }, new Dictionary<int, Dictionary<int, int>>(), null, 0f);
            Check(a.JointPick != 11, "joint plan moved the fighter onto a non-reciprocating attacker");
            Check(ManagedChargeTargetPlanner.Plan(new[] { a }, new Dictionary<int, int>())[0] != 11,
                "per-fighter fallback still present");
        });
        Run("active 2v1 peels onto merely free nearby enemy", () =>
        {
            // The peel target is not attacking anyone: the no-2v1-while-free-
            // enemy-nearby rule still breaks the double-up.
            var fs = new[]
            {
                Fighter(1, 10, Opt(10, 2f), Opt(12, 1f, incoming: false)),
                Fighter(2, 10, Opt(10, 2f), Opt(12, 1f, incoming: false))
            };
            var picks = ManagedChargeTargetPlanner.Plan(fs, new Dictionary<int, int>());
            Check(picks[0] != picks[1], $"2v1 kept with free enemy nearby {picks[0]},{picks[1]}");
            Check((picks[0] == 12 && picks[1] == 10) || (picks[0] == 10 && picks[1] == 12),
                $"unexpected peel {picks[0]},{picks[1]}");
        });
        Run("incoming peel beats non-incoming peel for peeler choice", () =>
        {
            // Both attackers have a valid peel, but only fighter 1's peel is
            // incoming: fighter 1 should be the one released.
            var fs = new[]
            {
                Fighter(1, 10, Opt(10, 2f), Opt(11, 1.5f, incoming: true)),
                Fighter(2, 10, Opt(10, 2f), Opt(12, 1.5f, incoming: false))
            };
            var picks = ManagedChargeTargetPlanner.Plan(fs, new Dictionary<int, int>());
            Check(picks[0] == 11 && picks[1] == 10, $"incoming peeler not preferred {picks[0]},{picks[1]}");
        });
        Run("recent rear hit breaks soft hold but never interrupts an attack", () =>
        {
            var f = Pf(1, 10, Opt(10, 5f, incoming: false),
                new C(11, 0.25f, 1.5f, -1f, false, recentHit: true));
            f.HoldTarget = 10;
            f.HoldAge = 0.2f;
            Check(Plan(f)[0] == 11, "ignored a real hit from behind");
            f.Held = true;
            Check(Plan(f)[0] == 10, "interrupted an attack");
        });
        Run("a rear attacker is paired even with no hit and bad geometry", () =>
        {
            var me = JF(1, 1, 10, Opt(10, 8f, incoming: false), Opt(11, 0.2f, incoming: true, front: -1f, dist: 2f));
            var enemy = JF(11, 2, 1, Opt(1, 1f, incoming: true, dist: 2f));
            var plans = ManagedChargeTargetPlanner.PlanJoint(new[] { me, enemy }, new Dictionary<int, Dictionary<int, int>>(), null, 0f);
            Check(plans.Count == 1 && me.JointPick == 11 && enemy.JointPick == 1, $"rear pair {me.JointPick},{enemy.JointPick}");
        });
        Run("bilateral improvement takes precedence over individual threat preference", () =>
        {
            var a = Fighter(1, 10, Opt(10, 1f, incoming: false, dist: 2.7f), Opt(11, 1.8f, incoming: false),
                new C(12, 0.2f, 1f, -1f, false, recentHit: true));
            var b = Fighter(2, 11, Opt(11, 1f, dist: 2.7f), Opt(10, 1.8f, incoming: false));
            Check(Plan(a, b).SequenceEqual(new[] { 11, 10 }), "awareness blocked the geometric exchange");
        });
        Run("a chase saving can justify an exchange when the ally has an equally easy fight", () =>
        {
            var a = Fighter(1, 10, new C(10, 3f, 2.2f, 1f, true, projectedDistance: 4.5f),
                Opt(11, 1f, incoming: false, front: 0.1f));
            var b = Fighter(2, 11, Opt(11, 3f), Opt(10, 0.9f, incoming: false));
            Check(Plan(a, b).SequenceEqual(new[] { 11, 10 }), "both incumbent grades beat the easier exchange");
            b.Held = true;
            Check(Plan(a, b).SequenceEqual(new[] { 10, 11 }), "interrupted the ally's attack");
            b.Held = false;
            b.Options = new[] { Opt(11, 3f), new C(10, 2f, 1f, 1f, false, pathDistance: 2.2f) };
            Check(Plan(a, b).SequenceEqual(new[] { 10, 11 }), "one fighter saved chasing by sending their ally on a detour");
        });
        Run("larger chase saving wins among overlapping exchanges", () =>
        {
            var a = Fighter(1, 10, Opt(10, 1f, incoming: false, dist: 3f), Opt(11, 8f, incoming: false, dist: 2.3f), Opt(12, 2f, incoming: false));
            var b = Fighter(2, 11, Opt(11, 1f, incoming: false, dist: 2.8f), Opt(10, 4f, incoming: false, dist: 2.6f));
            var c = Fighter(3, 12, Opt(12, 1f, incoming: false, dist: 3f), Opt(10, 2f, incoming: false));
            Check(Plan(a, b, c).SequenceEqual(new[] { 12, 11, 10 }), "first eligible pair blocked a much easier exchange");
        });
        Run("a nearby free enemy beyond the old peel radius breaks a double-up, but a long detour does not", () =>
        {
            var a = Fighter(1, 10, Opt(10, 8f), Opt(11, 1f, incoming: false, dist: 3f));
            var b = Fighter(2, 10, Opt(10, 8f, incoming: false));
            Check(Plan(a, b).SequenceEqual(new[] { 11, 10 }), "free nearby opponent ignored");
            a.Options = new[] { Opt(10, 8f), new C(11, 1f, 20f, 1f, false, pathDistance: 25f) };
            Check(Plan(a, b).SequenceEqual(new[] { 10, 10 }), "peel ignored a long detour");
        });
        Run("free fighter helps a nearby outnumbered ally without ignoring their own threat", () =>
        {
            var rescue = new C(11, 1f, 1.7f, 0.4f, false, pressuredAlly: 2);
            var helper = Fighter(1, -1, Opt(10, 3f, incoming: false), rescue);
            Check(Plan(helper)[0] == 11, "uninvolved enemy beat a nearby rescue");

            var defending = Pf(1, 10, Opt(10, 2f), rescue);
            Check(Plan(defending)[0] == 10, "abandoned the helper's active fight for a rescue");
        });
        Run("help targets an uncovered attacker and never joins an unnecessary 2v1", () =>
        {
            var helper = Fighter(1, -1, Opt(10, 2f, incoming: false),
                new C(11, 3f, 1.7f, 1f, false, pressuredAlly: 2));
            var ally = Pf(2, 11, Opt(11, 4f));
            Check(Plan(helper, ally).SequenceEqual(new[] { 10, 11 }), "joined already covered attacker");
        });
        Run("a fighter peeling from a shared target can intercept an attacker on an ally", () =>
        {
            var a = Fighter(1, 10, Opt(10, 8f), Opt(11, 5f, incoming: false),
                new C(12, 1f, 2.5f, 0.1f, false, pressuredAlly: 3));
            var b = Fighter(2, 10, Opt(10, 8f, incoming: false));
            a.HoldTarget = 10; a.HoldAge = 0.1f;
            Check(Plan(a, b).SequenceEqual(new[] { 12, 10 }), "pileup peel ignored the endangered ally");
        });
        Run("coverage repair finds a full assignment when greedy fails", () =>
        {
            var a = Fighter(1, -1, Opt(10, 5f, incoming: false), Opt(11, 1f, incoming: false));
            var b = Fighter(2, -1, Opt(10, 2f, incoming: false));
            Check(Plan(a, b).SequenceEqual(new[] { 11, 10 }), "shared instead of moving flexible first picker");
            b.PendingNearby = true;
            Check(Plan(b, Fighter(3, -1, Opt(10, 5f, incoming: false))).SequenceEqual(new[] { -1, 10 }),
                "unchecked alternatives were treated as outnumbered");
        });
        Run("four-way pile peels to free nearby enemies at any bearing", () =>
        {
            F[] fs = Enumerable.Range(1, 4).Select(id =>
            {
                var f = Fighter(id, 10, Opt(10, 8f, incoming: id == 1),
                    Opt(10 + id, 1f, incoming: false, front: -0.7f));
                f.HoldTarget = 10;
                f.HoldAge = 0.3f;
                return f;
            }).ToArray();
            fs[0].Held = true;
            var picks = Plan(fs);
            Check(picks.SequenceEqual(new[] { 10, 12, 13, 14 }), $"pile survived: {string.Join(",", picks)}");
        });
        Run("larger pile including an external claim peels without stealing coverage", () =>
        {
            F[] fs = {
                Fighter(1, 10, Opt(10, 8f, incoming: false), Opt(11, 1f, incoming: false)),
                Fighter(2, 10, Opt(10, 8f, incoming: false), Opt(12, 1f, incoming: false))
            };
            foreach (F f in fs) { f.HoldTarget = 10; f.HoldAge = 0.2f; }
            var picks = ManagedChargeTargetPlanner.Plan(fs, new Dictionary<int, int> { [10] = 1, [11] = 1 });
            Check(picks.SequenceEqual(new[] { 10, 12 }), "ignored the free enemy or stole the external claim");
        });
        Run("blocked incumbent is not preserved by the soft hold", () =>
        {
            var f = Fighter(1, 10, Opt(11, 1f, incoming: false));
            f.HoldTarget = 10; f.HoldAge = 0.2f; f.CurrentBlocked = true;
            Check(Plan(f)[0] == 11, "held a blocked target");
        });
        Run("20v20 opening pairs both teams without committed targets or incoming flags", () =>
        {
            F[] BuildTeam(int start, int enemy, int team, int skew) => Enumerable.Range(0, 20).Select(i =>
            {
                var f = Fighter(start + i, -1, Enumerable.Range(0, 20).Select(j =>
                    Opt(enemy + j, j == (i + skew) % 20 ? 3f : j == i ? 2f : 1f, incoming: false))
                    .ToArray());
                f.Team = team;
                return f;
            }).ToArray();
            F[] sideA = BuildTeam(1, 101, 2, 1), sideB = BuildTeam(101, 1, 3, 2);
            ManagedChargeTargetPlanner.SeedOpenings(sideA.Concat(sideB).ToList(),
                new Dictionary<int, Dictionary<int, int>>());
            int[] a = Plan(sideA), b = Plan(sideB);
            Check(a.Distinct().Count() == 20 && b.Distinct().Count() == 20, "opening shared a target");
            Check(Enumerable.Range(0, 20).All(i => b[a[i] - 101] == sideA[i].Id),
                "opening produced one-way chains");
        });
        // ---- joint local reassignment ----
        Run("2v2 diagonal crossing switches all four fighters in one joint move", () =>
        {
            var f1 = JF(1, 1, 3, Opt(3, 1f, false, 0.2f, 3f), Opt(4, 1f, false, 1f, 1f));
            var f2 = JF(2, 1, 4, Opt(4, 1f, false, 0.2f, 3f), Opt(3, 1f, false, 1f, 1f));
            var f3 = JF(3, 2, 1, Opt(1, 1f, false, 0.2f, 3f), Opt(2, 1f, false, 1f, 1f));
            var f4 = JF(4, 2, 2, Opt(2, 1f, false, 0.2f, 3f), Opt(1, 1f, false, 1f, 1f));
            f1.CurrentIncoming = true;
            var fs = new[] { f1, f2, f3, f4 };
            var plans = ManagedChargeTargetPlanner.PlanJoint(fs, new Dictionary<int, Dictionary<int, int>>(), null, 0f);
            Check(plans.Count == 1 && plans[0].Ids.Length == 4, $"joint groups {plans.Count}");
            Check(f1.JointPick == 4 && f2.JointPick == 3 && f3.JointPick == 2 && f4.JointPick == 1,
                $"joint targets {f1.JointPick},{f2.JointPick},{f3.JointPick},{f4.JointPick}");
            Check(Plan(fs).SequenceEqual(new[] { 4, 3, 2, 1 }), "per-team plan ignored the joint pick");
        });
        Run("joint switch is refused when the attacker stays on the fighter", () =>
        {
            var f1 = JF(1, 1, 3, Opt(3, 1f, false, 0.2f, 3f), Opt(4, 1f, false, 1f, 1f));
            var f2 = JF(2, 1, 4, Opt(4, 1f, false, 0.2f, 3f), Opt(3, 1f, false, 1f, 1f));
            var f3 = JF(3, 2, 1, Opt(1, 1f, false, 0.2f, 3f), Opt(2, 1f, false, 1f, 1f));
            var f4 = JF(4, 2, 2, Opt(2, 1f, false, 0.2f, 3f), Opt(1, 1f, false, 1f, 1f));
            f1.CurrentIncoming = true;
            // The attacker cannot move because its own write is in flight; an
            // attack stage would no longer block a coordinated switch.
            f3.Held = true; f3.PendingWrite = true; f3.HeldReason = "pending-write";
            var plans = ManagedChargeTargetPlanner.PlanJoint(new[] { f1, f2, f3, f4 }, new Dictionary<int, Dictionary<int, int>>(), null, 0f);
            Check(plans.Count == 0, $"left a live attacker behind: {plans.Count}");
        });
        Run("joint group breaks a standing 2v1 when a free nearby enemy is in the group", () =>
        {
            var f1 = JF(1, 1, 3, Opt(3, 1f, false, 1f, 1f), Opt(4, 1f, false, 0.5f, 2f));
            var f2 = JF(2, 1, 3, Opt(3, 1f, false, 1f, 1f), Opt(4, 1f, false, 0.5f, 2.2f));
            var f3 = JF(3, 2, 1, Opt(1, 1f, false, 1f, 1f), Opt(2, 1f, false, 0.5f, 2.5f));
            var f4 = JF(4, 2, 2, Opt(2, 1f, false, 1f, 1f), Opt(1, 1f, false, 0.3f, 2.5f));
            var fs = new[] { f1, f2, f3, f4 };
            var plans = ManagedChargeTargetPlanner.PlanJoint(fs, new Dictionary<int, Dictionary<int, int>>(), null, 0f);
            Check(plans.Count == 1, $"no joint group for standing 2v1: {plans.Count}");
            Check(f1.JointPick == 4 && f2.JointPick == 3, $"2v1 not broken: {f1.JointPick},{f2.JointPick}");
        });
        Run("a crossed 2v2 inside a connected 20-fighter scrum still switches jointly", () =>
        {
            var scrum = new List<F>();
            for (int i = 1; i <= 10; i++)
                scrum.Add(JF(i, 1, -1, Opt(10 + i, 1f, false, 1f, 1f), Opt(10 + (i % 10) + 1, 1f, false, 1f, 1f)));
            for (int k = 1; k <= 10; k++)
                scrum.Add(JF(10 + k, 2, -1, Opt(k, 1f, false, 1f, 1f), Opt(k == 1 ? 10 : k - 1, 1f, false, 1f, 1f)));
            var f1 = JF(101, 1, 103, Opt(103, 1f, false, 0.2f, 3f), Opt(104, 1f, false, 1f, 1f));
            var f2 = JF(102, 1, 104, Opt(104, 1f, false, 0.2f, 3f), Opt(103, 1f, false, 1f, 1f));
            var f3 = JF(103, 2, 101, Opt(101, 1f, false, 0.2f, 3f), Opt(102, 1f, false, 1f, 1f));
            var f4 = JF(104, 2, 102, Opt(102, 1f, false, 0.2f, 3f), Opt(101, 1f, false, 1f, 1f));
            f1.CurrentIncoming = true;
            var all = scrum.Concat(new[] { f1, f2, f3, f4 }).ToArray();
            var plans = ManagedChargeTargetPlanner.PlanJoint(all, new Dictionary<int, Dictionary<int, int>>(), null, 0f);
            Check(plans.Any(pl => pl.Ids.Contains(101) && pl.Ids.Contains(104)), $"crossing lost in scrum: {plans.Count} plans");
            Check(f1.JointPick == 104 && f2.JointPick == 103 && f3.JointPick == 102 && f4.JointPick == 101,
                $"crossing targets {f1.JointPick},{f2.JointPick},{f3.JointPick},{f4.JointPick}");
        });
        Run("a local 2v2 switches inside an engaged 20-fighter scrum without chasing", () =>
        {
            var scrum = new List<F>();
            for (int i = 1; i <= 10; i++)
                scrum.Add(JF(i, 1, 10 + i, Opt(10 + i, 1f, false, 1f, 1f), Opt(10 + (i % 10) + 1, 1f, false, 1f, 1f)));
            for (int k = 1; k <= 10; k++)
                scrum.Add(JF(10 + k, 2, k, Opt(k, 1f, false, 1f, 1f), Opt(k == 1 ? 10 : k - 1, 1f, false, 1f, 1f)));
            var f1 = JF(101, 1, 103, Opt(103, 1f, false, 0.2f, 3f), Opt(104, 1f, false, 1f, 1f));
            var f2 = JF(102, 1, 104, Opt(104, 1f, false, 0.2f, 3f), Opt(103, 1f, false, 1f, 1f));
            var f3 = JF(103, 2, 101, Opt(101, 1f, false, 0.2f, 3f), Opt(102, 1f, false, 1f, 1f));
            var f4 = JF(104, 2, 102, Opt(102, 1f, false, 0.2f, 3f), Opt(101, 1f, false, 1f, 1f));
            f1.CurrentIncoming = true;
            var all = scrum.Concat(new[] { f1, f2, f3, f4 }).ToArray();
            ManagedChargeTargetPlanner.PlanJoint(all, new Dictionary<int, Dictionary<int, int>>(), null, 0f);
            Check(f1.JointPick == 104 && f2.JointPick == 103 && f3.JointPick == 102 && f4.JointPick == 101,
                $"engaged crossing targets {f1.JointPick},{f2.JointPick},{f3.JointPick},{f4.JointPick}");
        });
        Run("exchange is refused when one fighter would take a much longer approach", () =>
        {
            var f1 = JF(1, 1, 3, Opt(3, 1f, false, 0.2f, 3f), Opt(4, 1f, false, 1f, 1f));
            var f2 = JF(2, 1, 4, Opt(4, 1f, false, 1f, 1f), Opt(3, 1f, false, 0.5f, 2.5f));
            var f3 = JF(3, 2, 1, Opt(1, 1f, false, 1f, 1f));
            var f4 = JF(4, 2, 2, Opt(2, 1f, false, 1f, 1f));
            var plans = ManagedChargeTargetPlanner.PlanJoint(new[] { f1, f2, f3, f4 }, new Dictionary<int, Dictionary<int, int>>(), null, 0f);
            Check(plans.Count == 0, $"unfair exchange accepted: {plans.Count}");
        });
        Run("2v1 is not broken by a long approach to a far free enemy", () =>
        {
            var f1 = JF(1, 1, 3, Opt(3, 1f, false, 1f, 1f), Opt(4, 1f, false, 0.5f, 3f));
            var f2 = JF(2, 1, 3, Opt(3, 1f, false, 1f, 1f));
            var f3 = JF(3, 2, 1, Opt(1, 1f, false, 1f, 1f));
            var f4 = JF(4, 2, 2, Opt(2, 1f, false, 1f, 1f));
            var plans = ManagedChargeTargetPlanner.PlanJoint(new[] { f1, f2, f3, f4 }, new Dictionary<int, Dictionary<int, int>>(), null, 0f);
            Check(plans.Count == 0, $"chased a far free enemy: {plans.Count}");
        });
        Run("an approach through a teammate loses to an equally close clear route", () =>
        {
            var a = JF(1, 1, 5, Opt(5, 1f, false, 0.2f, 3.5f),
                new C(6, 2f, 2f, 1f, false, crossing: 2),
                new C(7, 1f, 2.5f, 1f, false, crossing: 0));
            var x = JF(5, 2, -1, Opt(1, 1f, false, 1f, 3.5f));
            var y = JF(6, 2, -1, Opt(2, 1f, false, 1f, 2f));
            var z = JF(7, 2, -1, Opt(3, 1f, false, 1f, 2.5f));
            var plans = ManagedChargeTargetPlanner.PlanJoint(new[] { a, x, y, z }, new Dictionary<int, Dictionary<int, int>>(), null, 0f);
            Check(a.JointPick != 6, $"crossed route chosen: {a.JointPick}");
        });
        Run("clean mutual 2v2 plans all four fighters together", () =>
        {
            var a = JF(1, 1, 10, new C(10, 1f, 1.2f, 1f, false, crossing: 1), new C(11, 1f, 1.1f, 1f, false));
            var b = JF(2, 1, 11, new C(11, 1f, 1.2f, 1f, false, crossing: 1), new C(10, 1f, 1.1f, 1f, false));
            var x = JF(10, 2, 1, new C(1, 1f, 1.2f, 1f, false, crossing: 1), new C(2, 1f, 1.1f, 1f, false));
            var y = JF(11, 2, 2, new C(2, 1f, 1.2f, 1f, false, crossing: 1), new C(1, 1f, 1.1f, 1f, false));
            a.CurrentIncoming = true; b.CurrentIncoming = true;
            a.CurrentInMeleeFront = true; b.CurrentInMeleeFront = true;
            var all = new[] { a, b, x, y };
            var plans = ManagedChargeTargetPlanner.PlanJoint(all, new Dictionary<int, Dictionary<int, int>>(), null, 0f);
            Check(plans.Count == 1 && plans[0].AllIds.Length == 4, $"not a four-way plan: {plans.Count}");
            Check(a.JointPick == 11 && b.JointPick == 10 && x.JointPick == 2 && y.JointPick == 1,
                $"four-way targets {a.JointPick},{b.JointPick},{x.JointPick},{y.JointPick}");
        });
        Run("2v2 is not planned when one enemy cannot complete the swap", () =>
        {
            var a = JF(1, 1, 10, new C(10, 1f, 1.2f, 1f, false, crossing: 1), new C(11, 1f, 1.1f, 1f, false));
            var b = JF(2, 1, 11, new C(11, 1f, 1.2f, 1f, false, crossing: 1), new C(10, 1f, 1.1f, 1f, false));
            var x = JF(10, 2, 1, Opt(1, 1f, false, 1f, 1.2f));
            var y = JF(11, 2, 2, new C(2, 1f, 1.2f, 1f, false, crossing: 1), new C(1, 1f, 1.1f, 1f, false));
            a.CurrentIncoming = true; b.CurrentIncoming = true;
            a.CurrentInMeleeFront = true; b.CurrentInMeleeFront = true;
            var plans = ManagedChargeTargetPlanner.PlanJoint(new[] { a, b, x, y }, new Dictionary<int, Dictionary<int, int>>(), null, 0f);
            Check(plans.Count == 0 || !plans[0].AllIds.Contains(10), $"half swap planned: {plans.Count}");
        });
        Run("a non-attacking teammate target stays excluded", () =>
        {
            var me = Fighter(1, 10, Opt(10, 5f, incoming: false), Opt(11, 3f, incoming: false));
            var mate = Fighter(2, 11, Opt(11, 5f, incoming: false), Opt(10, 1f, incoming: false));
            Check(Plan(me, mate)[0] != 11, "joined a teammate's target without being attacked");
        });
        Run("a standing 2v1 ends when the free enemy is 6 m away, but not at 20 m", () =>
        {
            var a = Fighter(1, 10, Opt(10, 8f), new C(11, 1f, 6f, 1f, false, pathDistance: 6.5f));
            var b = Fighter(2, 10, Opt(10, 8f, incoming: false));
            Check(Plan(a, b).SequenceEqual(new[] { 11, 10 }), "6 m free enemy did not end the 2v1");
            a.Options = new[] { Opt(10, 8f), new C(11, 1f, 20f, 1f, false, pathDistance: 22f) };
            Check(Plan(a, b).SequenceEqual(new[] { 10, 10 }), "chased a 9 m free enemy");
        });
        Run("snapshot format round-trips every planner input and the plan is unchanged", () =>
        {
            var a = JF(1, 1, 10, new C(10, 1.25f, 1.2f, 0.9f, true, true, 1.3f, 2.1f, 7, 2, 0.8f), Opt(11, 0.3f, false, -0.5f, 5.5f));
            a.CurrentIncoming = true; a.CurrentInMeleeFront = true; a.Held = true; a.HeldReason = "attack-stage";
            a.HoldTarget = 10; a.HoldAge = 0.37f; a.Reach = 1.62f;
            var b = JF(11, 2, -1);
            var back = Replay.RoundTrip(new[] { a, b });
            Check(back[0].Id == 1 && back[0].Team == 1 && back[0].Current == 10, "ids");
            Check(back[0].Held && back[0].HeldReason == "attack-stage" && back[0].CurrentIncoming && back[0].CurrentInMeleeFront, "flags");
            Check(back[0].HoldTarget == 10 && back[0].HoldAge == 0.37f && back[0].Reach == 1.62f, "hold/reach");
            Check(back[0].Options.Length == 2 && back[0].Options[0].Crossing == 2 && back[0].Options[0].PressuredAlly == 7
                && back[0].Options[0].Grade == 1.25f && back[0].Options[0].LeadDistance == 0.8f, "options");
            Check(back[1].HoldAge == float.MaxValue && back[1].Options.Length == 0, "defaults");
            var claims = new Dictionary<int, Dictionary<int, int>> { { 2, new Dictionary<int, int> { { 7, 2 }, { 9, 1 } } } };
            var parsed = ManagedChargeTargetPlanner.ParseClaims(ManagedChargeTargetPlanner.FormatClaims(claims));
            Check(parsed[2][7] == 2 && parsed[2][9] == 1, "claims");
        });
        Run("tracing records a reason for every fighter without changing the picks", () =>
        {
            F[] Build() => new[]
            {
                JF(1, 1, 3, Opt(3, 1f, false, 0.2f, 3f), Opt(4, 1f, false, 1f, 1f)),
                JF(2, 1, 4, Opt(4, 1f, false, 0.2f, 3f), Opt(3, 1f, false, 1f, 1f)),
                JF(3, 2, 1, Opt(1, 1f, false, 0.2f, 3f), Opt(2, 1f, false, 1f, 1f)),
                JF(4, 2, 2, Opt(2, 1f, false, 0.2f, 3f), Opt(1, 1f, false, 1f, 1f))
            };
            int[] Run1(bool tracing)
            {
                ManagedChargeTargetPlanner.Tracing = tracing;
                F[] fs = Build();
                var ext = new Dictionary<int, Dictionary<int, int>>();
                ManagedChargeTargetPlanner.PlanJoint(fs, ext, null, 0f);
                var picks = new List<int>();
                foreach (var team in fs.GroupBy(f => f.Team).OrderBy(g => g.Key))
                    picks.AddRange(ManagedChargeTargetPlanner.Plan(team.OrderBy(f => f.Id).ToArray(), new Dictionary<int, int>()));
                if (tracing) Check(fs.All(f => !string.IsNullOrEmpty(f.Why)), "a fighter has no reason");
                return picks.ToArray();
            }
            int[] off = Run1(false), on = Run1(true);
            ManagedChargeTargetPlanner.Tracing = false;
            Check(off.SequenceEqual(on), $"tracing changed the picks: {string.Join(",", off)} vs {string.Join(",", on)}");
        });
        Run("ai108: an approach swap must not break two mutual fights", () =>
        {
            // Both fighters are in a mutual engagement (their target attacks them
            // back). Swapping would be cheaper to walk, but would turn two
            // mutual pairs into a four-cycle where nobody faces their attacker.
            var a = JF(1, 1, 11, new C(11, 1f, 3f, 0.2f, true), new C(12, 1f, 1f, 1f, false));
            var b = JF(2, 1, 12, new C(12, 1f, 3f, 0.2f, true), new C(11, 1f, 1f, 1f, false));
            a.CurrentIncoming = true; b.CurrentIncoming = true;
            int[] picks = Plan(a, b);
            Check(picks.SequenceEqual(new[] { 11, 12 }), $"mutual fights broken by a swap: {picks[0]},{picks[1]}");
        });
        Run("a joint member that already holds its target is satisfied, not missing", () =>
        {
            var joint = new ManagedChargeTargetPlanner.JointPlan
            {
                AllIds = new[] { 178, 185 },
                AllTargets = new[] { 185, 178 },
                Ids = new[] { 178 },
                Targets = new[] { 185 }
            };
            // #185 already targets #178 (satisfied); #178 still targets #181.
            var missing = ManagedChargeTargetPlanner.MissingJointMembers(joint,
                id => id == 178, id => id == 185 ? 178 : 181);
            Check(missing.Count == 0, $"satisfied member counted as missing: {string.Join(",", missing)}");
            var missing2 = ManagedChargeTargetPlanner.MissingJointMembers(joint,
                id => id == 178, id => 181);
            Check(missing2.Count == 1 && missing2[0] == "#185->#178", $"real gap not reported: {string.Join(",", missing2)}");
        });
        Run("a coordinated switch may include a fighter that is mid-attack", () =>
        {
            F[] Pair(bool pendingWrite)
            {
                var me = JF(1, 1, 10, Opt(10, 1f, false, 1f, 3f), Opt(11, 1f, true, 1f, 1.2f));
                var enemy = JF(11, 2, 1, Opt(1, 1f, true, 1f, 1.2f));
                me.Held = true; me.HeldReason = pendingWrite ? "pending-write" : "attack-stage";
                enemy.Held = true; enemy.HeldReason = pendingWrite ? "pending-write" : "attack-stage";
                if (pendingWrite) { me.PendingWrite = true; enemy.PendingWrite = true; }
                return new[] { me, enemy };
            }
            F[] attacking = Pair(false);
            var plans = ManagedChargeTargetPlanner.PlanJoint(attacking, new Dictionary<int, Dictionary<int, int>>(), null, 0f);
            Check(plans.Count == 1 && attacking[0].JointPick == 11 && attacking[1].JointPick == 1,
                $"attack stage blocked the switch: {plans.Count}");
            F[] pending = Pair(true);
            var blocked = ManagedChargeTargetPlanner.PlanJoint(pending, new Dictionary<int, Dictionary<int, int>>(), null, 0f);
            Check(blocked.Count == 0, $"a pending write was planned over: {blocked.Count}");
        });
        Run("a 2v2 swaps on distance alone when the approach cost is neutral", () =>
        {
            // My target is 3 m away in front; my teammate's target is 1 m from me
            // (and vice versa). Approach cost prefers the current pairing because
            // the crossed targets are behind, but the walk is 4 m shorter overall.
            var a = JF(1, 1, 10, new C(10, 1f, 3f, 1f, false), new C(11, 1f, 1f, -1f, false));
            var b = JF(2, 1, 11, new C(11, 1f, 3f, 1f, false), new C(10, 1f, 1f, -1f, false));
            var x = JF(10, 2, 1, new C(1, 1f, 3f, 1f, false), new C(2, 1f, 1f, -1f, false));
            var y = JF(11, 2, 2, new C(2, 1f, 3f, 1f, false), new C(1, 1f, 1f, -1f, false));
            a.CurrentInMeleeFront = true; b.CurrentInMeleeFront = true;
            var plans = ManagedChargeTargetPlanner.PlanJoint(new[] { a, b, x, y }, new Dictionary<int, Dictionary<int, int>>(), null, 0f);
            Check(plans.Count == 1 && plans[0].AllIds.Length == 4, $"no four-way plan: {plans.Count}");
            Check(a.JointPick == 11 && b.JointPick == 10 && x.JointPick == 2 && y.JointPick == 1,
                $"distance swap targets {a.JointPick},{b.JointPick},{x.JointPick},{y.JointPick}");
        });
        Run("a 2v2 does not drag in an enemy fighting someone outside the pair", () =>
        {
            var a = JF(1, 1, 10, new C(10, 1f, 3f, 1f, false), new C(11, 1f, 1f, 1f, false));
            var b = JF(2, 1, 11, new C(11, 1f, 3f, 1f, false), new C(10, 1f, 1f, 1f, false));
            var x = JF(10, 2, 1, new C(1, 1f, 3f, 1f, false), new C(2, 1f, 1f, 1f, false));
            var y = JF(11, 2, 99, new C(2, 1f, 3f, 1f, false), new C(1, 1f, 1f, 1f, false));
            a.CurrentInMeleeFront = true; b.CurrentInMeleeFront = true;
            var plans = ManagedChargeTargetPlanner.PlanJoint(new[] { a, b, x, y }, new Dictionary<int, Dictionary<int, int>>(), null, 0f);
            // Other mechanisms may legitimately plan; what must never happen is the
            // enemy that is fighting someone outside this pair being moved onto one.
            Check(!plans.Exists(p => p.Ids.Contains(11)), "dragged in an outside fight");
        });
        Run("a diagonal approach loses to a clean lane when one exists", () =>
        {
            // Current target sits behind a fighting pair (crossing 2). A clean enemy
            // is a little further and scores lower, but the walk is open.
            var f = Fighter(1, 10,
                new C(10, 4f, 1.4f, 1f, false, crossing: 2),
                new C(11, 1f, 2.6f, 1f, false, crossing: 0));
            Check(Plan(f)[0] == 11, "kept walking through a fighting pair");
            var g = Fighter(2, 10,
                new C(10, 4f, 1.4f, 1f, false, crossing: 0),
                new C(11, 1f, 2.6f, 1f, false, crossing: 0));
            Check(Plan(g)[0] == 10, "abandoned a clean incumbent for a worse option");
        });
        Run("a mutual fight is never abandoned for a clean lane", () =>
        {
            var f = Fighter(1, 10,
                new C(10, 4f, 1.4f, 1f, false, crossing: 2),
                new C(11, 1f, 2.6f, 1f, false, crossing: 0));
            f.CurrentIncoming = true;
            Check(Plan(f)[0] == 10, "left an attacker for a clean lane");
        });
        Run("a 2v2 swaps to remove a crossing even when the walk is not shorter", () =>
        {
            // Swapped lanes at 3.7 m: beyond the ordinary 3.25 m relief, inside the
            // crossing-swap relief, and 1.4 m longer overall (inside the -1.5 m
            // crossing tolerance) -- the diagonal is what is being bought off.
            var a = JF(1, 1, 10, new C(10, 1f, 3.0f, 1f, false, crossing: 1), new C(11, 1f, 3.7f, -1f, false, crossing: 0));
            var b = JF(2, 1, 11, new C(11, 1f, 3.0f, 1f, false, crossing: 1), new C(10, 1f, 3.7f, -1f, false, crossing: 0));
            var x = JF(10, 2, 1, new C(1, 1f, 3.0f, 1f, false), new C(2, 1f, 3.2f, -1f, false));
            var y = JF(11, 2, 2, new C(2, 1f, 3.0f, 1f, false), new C(1, 1f, 3.2f, -1f, false));
            a.CurrentInMeleeFront = true; b.CurrentInMeleeFront = true;
            var plans = ManagedChargeTargetPlanner.PlanJoint(new[] { a, b, x, y }, new Dictionary<int, Dictionary<int, int>>(), null, 0f);
            Check(plans.Count == 1 && a.JointPick == 11 && b.JointPick == 10 && x.JointPick == 2 && y.JointPick == 1,
                $"crossing-removal swap missing: {plans.Count} [{a.JointPick},{b.JointPick},{x.JointPick},{y.JointPick}]");
        });
        Run("a swap never creates a crossing lane", () =>
        {
            var a = Fighter(1, 10, new C(10, 1f, 2f, 1f, false, crossing: 0), new C(11, 2f, 1f, 1f, false, crossing: 1));
            var b = Fighter(2, 11, new C(11, 1f, 2f, 1f, false, crossing: 0), new C(10, 2f, 1f, 1f, false, crossing: 0));
            Check(Plan(a, b).SequenceEqual(new[] { 10, 11 }), "swapped into a crossing lane");
        });
        Console.WriteLine($"PASS count={_passed}");
        return 0;
    }
}
