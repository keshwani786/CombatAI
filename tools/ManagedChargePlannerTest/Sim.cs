using System;
using System.Collections.Generic;
using System.Linq;
using CombatAI;
using F = CombatAI.ManagedChargeTargetPlanner.Fighter;
using C = CombatAI.ManagedChargeTargetPlanner.Candidate;

// Deterministic multi-tick simulation of the managed selector. It does not
// model native movement; agents walk straight at their target and stop in
// reach. Its purpose is to expose decisions that single-pass tests cannot:
// rules that never fire, ping-pong, and standing double-ups.
static class Sim
{
    sealed class Body
    {
        public int Id, Team;
        public float X, Y, Hx = 1f, Hy, Vx, Vy;
        public int Current = -1, HoldTarget = -1;
        public float HoldAge = float.MaxValue;
        public bool Alive = true;
    }

    public static bool Debug;
    static readonly float Lead = float.TryParse(Environment.GetEnvironmentVariable("SIMLEAD"), out float l) ? l : 0.45f;
    const float Dt = 0.30f;
    const float Speed = 2.5f;
    const float Reach = 1.15f;
    const float Radius = 6.2f;

    public static int Run()
    {
        ScenarioCrossed2v2();
        ScenarioScrum(20);
        ScenarioCrossedScrum(20);
        Debug = Environment.GetEnvironmentVariable("SIMDEBUG") == "1";
        ManagedChargeTargetPlanner.Tracing = Environment.GetEnvironmentVariable("SIMTRACE") == "1";
        ScenarioDense(20);
        ScenarioLateCrossing();
        ScenarioCycle5v5();
        ScenarioFreeEnemy();
        return 0;
    }

    static void ScenarioCrossed2v2()
    {
        // A(-1,0) B(1,0) on team 1; Y(-1,2) X(1,2) on team 2.
        // Crossed opening: A->X, B->Y, X->A, Y->B. A clean exchange is
        // A->Y, B->X, which is straight for everyone.
        var bodies = new List<Body>
        {
            Mk(1, 1, -1, 0, 10), Mk(2, 1, 1, 0, 11),
            Mk(10, 2, 1, 2, 1), Mk(11, 2, -1, 2, 2)
        };
        Report("crossed 2v2", bodies, 60);
    }

    static void ScenarioScrum(int perSide)
    {
        var bodies = new List<Body>();
        for (int i = 0; i < perSide; i++)
        {
            float y = (i - (perSide - 1) / 2f) * 1.1f;
            bodies.Add(Mk(1 + i, 1, -3.5f, y, 100 + i));
            bodies.Add(Mk(100 + i, 2, 3.5f, y, 1 + i));
        }
        Report($"{perSide}v{perSide} line", bodies, 120);
    }

    static void ScenarioCrossedScrum(int perSide)
    {
        // Diagonal opening: fighter i aims at the enemy two ranks away, so
        // most lanes cross. This is the condition that produced the complaints.
        var bodies = new List<Body>();
        for (int i = 0; i < perSide; i++)
        {
            float y = (i - (perSide - 1) / 2f) * 1.1f;
            int shift = perSide / 2;
            bodies.Add(Mk(1 + i, 1, -3.5f, y, 100 + (i + shift) % perSide));
            bodies.Add(Mk(100 + i, 2, 3.5f, y, 1 + (i + shift) % perSide));
        }
        Report($"{perSide}v{perSide} crossed", bodies, 120);
    }

    static void ScenarioDense(int perSide)
    {
        // Both sides interleaved in one scrum: no clean front lines.
        var bodies = new List<Body>();
        for (int i = 0; i < perSide; i++)
        {
            int gx = i % 5, gy = i / 5;
            bodies.Add(Mk(1 + i, 1, -2.2f + gx * 1.1f, -2.2f + gy * 1.1f, 100 + (i + 7) % perSide));
            bodies.Add(Mk(100 + i, 2, -1.65f + gx * 1.1f, -1.65f + gy * 1.1f, 1 + (i + 3) % perSide));
        }
        Report($"{perSide}v{perSide} dense", bodies, 120);
    }

    static void ScenarioLateCrossing()
    {
        // Far apart, crossed lanes: the exchange only becomes worthwhile once
        // the two pairs have closed in. Measures whether look-ahead sees it
        // earlier than a reaction based on current positions.
        // Already walking: velocities are set, as they are in a live fight.
        // The enemies start just outside the 3.25 m relief window, so only a
        // look-ahead can see that the exchange is about to become possible.
        var bodies = new List<Body>
        {
            Mk(1, 1, -1.6f, 0, 10), Mk(2, 1, 1.6f, 0, 11),
            Mk(10, 2, 1.6f, 2.2f, 1), Mk(11, 2, -1.6f, 2.2f, 2)
        };
        foreach (Body b in bodies)
        {
            Body t = bodies.First(x => x.Id == b.Current);
            float dx = t.X - b.X, dy = t.Y - b.Y, d = MathF.Sqrt(dx * dx + dy * dy);
            b.Vx = dx / d * Speed; b.Vy = dy / d * Speed;
            b.Hx = dx / d; b.Hy = dy / d;
        }
        Report("late crossing", bodies, 100);
    }

    static void ScenarioCycle5v5()
    {
        // The live ai108 state after one approach swap: three intact mutual pairs
        // plus a four-cycle 1->12, 12->2, 2->11, 11->1. Does the planner repair it?
        var bodies = new List<Body>();
        for (int i = 1; i <= 5; i++)
        {
            float y = (i - 3) * 1.5f;
            bodies.Add(Mk(i, 1, -1.2f, y, 10 + i));
            bodies.Add(Mk(10 + i, 2, 1.2f, y, i));
        }
        Body Get(int id) => bodies.First(b => b.Id == id);
        Get(1).Current = 12; Get(12).Current = 2; Get(2).Current = 11; Get(11).Current = 1;
        foreach (Body b in bodies) { b.HoldTarget = b.Current; b.HoldAge = 5f; }
        Report("5v5 four-cycle (ai108)", bodies, 60);
    }

    static void ScenarioFreeEnemy()
    {
        // Team 1: A and B both on X (2v1). Team 2 has a free Y nearby.
        var bodies = new List<Body>
        {
            Mk(1, 1, -1, 0, 10), Mk(2, 1, 1, 0, 10),
            Mk(10, 2, 0, 1.2f, 1), Mk(11, 2, 0.4f, 3.6f, -1)
        };
        Report("2v1 with free enemy", bodies, 60);
    }

    static Body Mk(int id, int team, float x, float y, int target)
        => new Body { Id = id, Team = team, X = x, Y = y, Current = target };

    static void Report(string name, List<Body> bodies, int ticks)
    {
        var swaps = new ManagedChargeTargetPlanner.SwapMemory();
        var history = new Dictionary<int, List<(float t, int pre, int now)>>();
        int exchanges = 0, clean2v2 = 0, returns = 0, pileSamples = 0, maxPile = 0;
        int selfdefMisses = 0, selfdefChecks = 0;
        float firstExchange = -1f;
        var mutualSamples = new List<int>();
        float now = 0f;
        for (int tick = 0; tick < ticks; tick++)
        {
            var roster = new List<F>();
            var byId = bodies.ToDictionary(b => b.Id);
            foreach (Body b in bodies.Where(b => b.Alive))
            {
                var f = new F
                {
                    Id = b.Id, Team = b.Team, Current = b.Current,
                    HoldTarget = b.HoldTarget, HoldAge = b.HoldAge,
                    CurrentIncoming = b.Current >= 0 && byId.TryGetValue(b.Current, out Body t) && t.Current == b.Id,
                    CurrentInMeleeFront = b.Current >= 0 && byId.TryGetValue(b.Current, out Body inc)
                        && Dist(b, inc) <= Reach && Front(b, inc) >= 0.5f,
                    Options = Options(b, bodies, byId)
                };
                roster.Add(f);
            }
            if (roster.Count == 0) break;

            string snapFile = Environment.GetEnvironmentVariable("SIMSNAP");
            string snapOnly = Environment.GetEnvironmentVariable("SIMSNAPONLY");
            bool snapNow = !string.IsNullOrEmpty(snapFile) && (string.IsNullOrEmpty(snapOnly) || name.Contains(snapOnly));
            if (snapNow)
            {
                var lines = new List<string> { $"[MCSNAP] p={tick + 1} t={now:F2} claims=-" };
                lines.AddRange(roster.Select(f => $"[MCSNAP] p={tick + 1} " + ManagedChargeTargetPlanner.FormatFighter(f)));
                System.IO.File.AppendAllLines(snapFile, lines);
            }
            ManagedChargeTargetPlanner.SeedOpenings(roster, new Dictionary<int, Dictionary<int, int>>());
            var joints = ManagedChargeTargetPlanner.PlanJoint(roster.ToArray(),
                new Dictionary<int, Dictionary<int, int>>(), swaps, now);
            if (joints.Count > 0 && firstExchange < 0f) firstExchange = now;
            clean2v2 += joints.Count(j => j.AllIds.Length == 4);
            if (Debug && joints.Count > 0)
                foreach (var j in joints)
                    Console.WriteLine($"    t={now:F1} plan saving={j.Saving:F2} " + string.Join(" ", j.AllIds.Zip(j.AllTargets, (a, b) => $"{a}->{b}")));

            var picks = new Dictionary<int, int>();
            foreach (IGrouping<int, F> team in roster.GroupBy(f => f.Team))
            {
                F[] members = team.OrderBy(f => f.Id).ToArray();
                int[] p = ManagedChargeTargetPlanner.Plan(members, new Dictionary<int, int>(), swaps, now,
                    recordSwaps: true, approachSavings: null);
                for (int i = 0; i < members.Length; i++) picks[members[i].Id] = p[i];
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SIMSNAP"))
                    && (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SIMSNAPONLY"))
                        || name.Contains(Environment.GetEnvironmentVariable("SIMSNAPONLY"))))
                    System.IO.File.AppendAllLines(Environment.GetEnvironmentVariable("SIMSNAP"),
                        members.Select((m, i) => $"[MCPLAN] p={tick + 1} #{m.Id}={p[i]}"));
            }

            // Apply: an exchange is two teammates trading their old targets.
            var before = roster.ToDictionary(f => f.Id, f => f.Current);
            var exchangeIds = new HashSet<int>();
            foreach (IGrouping<int, F> team in roster.GroupBy(f => f.Team))
                foreach (F a in team)
                    foreach (F b in team)
                    {
                        if (a.Id >= b.Id) continue;
                        if (picks[a.Id] == before[b.Id] && picks[b.Id] == before[a.Id]
                            && before[a.Id] != before[b.Id]) exchangeIds.Add(a.Id);
                    }
            exchanges += exchangeIds.Count / 2;

            foreach (Body b in bodies.Where(b => b.Alive))
            {
                int pick = picks.TryGetValue(b.Id, out int p) ? p : b.Current;
                if (pick >= 0 && pick != b.Current)
                {
                    if (!history.TryGetValue(b.Id, out var h)) history[b.Id] = h = new List<(float, int, int)>();
                    h.Add((now, b.Current, pick));
                    b.Current = pick;
                    b.HoldTarget = pick;
                    b.HoldAge = 0f;
                }
                else b.HoldAge += Dt;
            }
            if (exchangeIds.Count > 0)
            {
                var ids = exchangeIds.ToList();
                for (int i = 0; i + 1 < ids.Count; i += 2) swaps.Record(ids[i], ids[i + 1], now);
            }

            Move(bodies, byId);
            now += Dt;

            // Metrics
            var piles = bodies.Where(b => b.Alive && b.Current >= 0)
                .GroupBy(b => (b.Team, b.Current)).Select(g => g.Count()).ToList();
            if (piles.Count > 0)
            {
                maxPile = Math.Max(maxPile, piles.Max());
                if (piles.Max() >= 2) pileSamples++;
            }
            // Rule under test: if an enemy within 2.5 m is targeting me, I should
            // be aiming at that enemy (unless my current target also targets me).
            foreach (Body b in bodies.Where(x => x.Alive))
            {
                List<Body> attackers = bodies.Where(e => e.Alive && e.Team != b.Team
                    && e.Current == b.Id && Dist(b, e) <= 20f).ToList();
                if (attackers.Count == 0) continue;
                bool currentMutual = b.Current >= 0 && byId.TryGetValue(b.Current, out Body cur) && cur.Current == b.Id;
                if (currentMutual) continue;
                // Only a close attacker, or a fighter with no fight in hand, must
                // be answered; a distant attacker is information, not an order.
                bool mustAnswer = b.Current < 0 || attackers.Any(a => Dist(b, a) <= 4f);
                if (!mustAnswer) continue;
                // A fighter still inside its write hold cannot switch yet; the
                // rule is about the decision once it is free to act.
                if (b.HoldAge < 1.2f) continue;
                selfdefChecks++;
                if (!attackers.Any(a => a.Id == b.Current))
                {
                    selfdefMisses++;
                    if (Debug && selfdefMisses <= 6)
                    {
                        Body atk = attackers[0];
                        F rf = roster.FirstOrDefault(x => x.Id == b.Id);
                        bool inOpts = rf != null && rf.Options.Any(o => o.Id == atk.Id);
                        int planned = picks.TryGetValue(b.Id, out int pv) ? pv : -99;
                        Console.WriteLine($"    miss t={now:F1} #{b.Id}->#{b.Current} planned=#{planned} attacker=#{atk.Id} d={Dist(b, atk):F2} hold={b.HoldAge:F2} inOpts={inOpts} joint={rf?.JointPick}");
                    }
                }
            }
            int mutual = bodies.Count(b => b.Alive && b.Current >= 0
                && byId.TryGetValue(b.Current, out Body t) && t.Current == b.Id) / 2;
            mutualSamples.Add(mutual);
        }

        foreach (var h in history.Values)
            for (int i = 0; i < h.Count; i++)
                for (int j = i + 1; j < h.Count; j++)
                {
                    if (h[j].t - h[i].t > 2f) break;
                    if (h[j].now == h[i].pre && h[i].now != h[j].now) { returns++; break; }
                }

        Console.WriteLine($"SIM {name}: ticks={ticks} exchanges={exchanges} clean2v2-plans={clean2v2} " +
            $"first-exchange={firstExchange:F1}s returns-within-2s={returns} pile-samples={pileSamples} max-pile={maxPile} " +
            $"mutual-pairs min/avg/max={mutualSamples.DefaultIfEmpty(0).Min()}/{mutualSamples.DefaultIfEmpty(0).Average():F1}/{mutualSamples.DefaultIfEmpty(0).Max()} " +
            $"selfdef-misses={selfdefMisses}/{selfdefChecks}");
        Console.WriteLine("    final: " + string.Join(" ", bodies.Where(b => b.Alive).OrderBy(b => b.Id)
            .Select(b => $"{b.Id}->{b.Current}")));
    }

    static void Move(List<Body> bodies, Dictionary<int, Body> byId)
    {
        foreach (Body b in bodies.Where(b => b.Alive))
        {
            if (b.Current < 0 || !byId.TryGetValue(b.Current, out Body t) || !t.Alive) continue;
            float dx = t.X - b.X, dy = t.Y - b.Y;
            float d = MathF.Sqrt(dx * dx + dy * dy);
            if (d <= Reach) { b.Vx = 0f; b.Vy = 0f; continue; }
            b.Hx = dx / d; b.Hy = dy / d;
            b.Vx = b.Hx * Speed; b.Vy = b.Hy * Speed;
            float step = MathF.Min(Speed * Dt, d - Reach);
            b.X += b.Hx * step;
            b.Y += b.Hy * step;
        }
    }

    static float Dist(Body a, Body b) => MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    static float Front(Body a, Body b)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y;
        float d = MathF.Sqrt(dx * dx + dy * dy);
        if (d < 0.001f) return 1f;
        return a.Hx * dx / d + a.Hy * dy / d;
    }

    static C[] Options(Body self, List<Body> bodies, Dictionary<int, Body> byId)
    {
        var list = new List<C>();
        foreach (Body e in bodies.Where(b => b.Alive && b.Team != self.Team))
        {
            float d = Dist(self, e);
            bool incomingKnown = e.Current == self.Id && d <= 20f;
            if ((d > Radius && !incomingKnown) || d < 0.05f) continue;
            float front = Front(self, e);
            bool incumbent = e.Id == self.Current;
            float grade = ManagedChargeTargetPlanner.Grade(d / Reach, d / Reach, front, incumbent);
            bool incoming = e.Current == self.Id;
            int crossing = 0;
            float rx = (e.X + e.Vx * Lead) - (self.X + self.Vx * Lead);
            float ry = (e.Y + e.Vy * Lead) - (self.Y + self.Vy * Lead);
            float len2 = rx * rx + ry * ry;
            foreach (Body mate in bodies.Where(b => b.Alive && b.Team == self.Team && b.Id != self.Id))
            {
                float ox = (mate.X + mate.Vx * Lead) - (self.X + self.Vx * Lead);
                float oy = (mate.Y + mate.Vy * Lead) - (self.Y + self.Vy * Lead);
                float along = (ox * rx + oy * ry) / len2;
                if (along < 0.15f || along > 0.95f) continue;
                float px = ox - rx * along, py = oy - ry * along;
                if (px * px + py * py <= 1f) crossing++;
            }
            int pressured = -1;
            if (e.Current >= 0 && byId.TryGetValue(e.Current, out Body ally) && ally.Team == self.Team
                && bodies.Count(x => x.Alive && x.Current == ally.Id && Dist(x, ally) <= 2.5f) >= 2) pressured = ally.Id;
            float lx = (e.X + e.Vx * Lead) - (self.X + self.Vx * Lead);
            float ly = (e.Y + e.Vy * Lead) - (self.Y + self.Vy * Lead);
            float lead = MathF.Sqrt(lx * lx + ly * ly);
            list.Add(new C(e.Id, grade, d, front, incoming, false, d, d, pressured, crossing, lead));
        }
        return list.ToArray();
    }
}
