using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using CombatAI;
using F = CombatAI.ManagedChargeTargetPlanner.Fighter;

// Re-runs one logged planner pass through the real planner, in the same order
// PlanAndPublish uses: SeedOpenings, PlanJoint, then Plan per team. Input is the
// [MCSNAP] lines the game writes (combatai.mchargelog full|snap). Output shows,
// per fighter, the replayed pick, the reason code, the rejected rules and
// whether it matches what the live run planned.
//
//   dotnet run --project tools/ManagedChargePlannerTest -- replay <log> [pass]
//
// Limits: the live swap memory (cooldowns, exchange locks) is not logged, so
// the replay starts with an empty one.
static class Replay
{
    internal sealed class PassData
    {
        public string Claims = "-";
        public readonly List<F> Fighters = new List<F>();
    }

    public static int Run(string[] args)
    {
        if (args.Length < 2 || !File.Exists(args[1]))
        {
            Console.WriteLine("usage: -- replay <logfile> [pass]");
            return 2;
        }
        // A log can hold several fights, and pass numbers restart per fight, so
        // the key is (fight, pass). Fight boundaries come from [MCTX] fight-start.
        var passes = new SortedDictionary<(int fight, int pass), PassData>();
        int fightNo = 0;
        var anomalous = new List<(int fight, int pass)>();
        var logged = new Dictionary<(int fight, int pass, int id), int>();
        var snap = new Regex(@"\[MCSNAP\] p=(\d+) (.*)$");
        var pass = new Regex(@"\[MCPASS\] p=(\d+) .* anomaly=1");
        var agent = new Regex(@"\[MCAG\] p=(\d+) t=\S+ #(\d+) .* planned=#(-?\d+)");
        var plan = new Regex(@"\[MCPLAN\] p=(\d+) #(\d+)=(-?\d+)");

        foreach (string line in File.ReadLines(args[1]))
        {
            if (line.Contains("[MCTX] fight-start")) fightNo++;
            Match m = snap.Match(line);
            if (m.Success)
            {
                int p = int.Parse(m.Groups[1].Value);
                string rest = m.Groups[2].Value;
                if (!passes.TryGetValue((fightNo, p), out PassData data)) passes[(fightNo, p)] = data = new PassData();
                if (rest.StartsWith("t="))
                {
                    Match c = Regex.Match(rest, @"claims=(\S+)");
                    if (c.Success) data.Claims = c.Groups[1].Value;
                }
                else if (ManagedChargeTargetPlanner.TryParseFighter(rest, out F fighter)) data.Fighters.Add(fighter);
                continue;
            }
            m = pass.Match(line);
            if (m.Success) anomalous.Add((fightNo, int.Parse(m.Groups[1].Value)));
            m = agent.Match(line);
            if (m.Success) logged[(fightNo, int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value))] = int.Parse(m.Groups[3].Value);
            m = plan.Match(line);
            if (m.Success) logged[(fightNo, int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value))] = int.Parse(m.Groups[3].Value);
        }
        if (passes.Count == 0)
        {
            Console.WriteLine("no [MCSNAP] lines found (use combatai.mchargelog full or snap)");
            return 1;
        }

        int wantPass = args.Length > 2 ? int.Parse(args[2]) : -1;
        int wantFight = args.Length > 3 ? int.Parse(args[3]) : -1;
        (int fight, int pass) chosen;
        if (wantPass >= 0)
        {
            var candidates = passes.Keys.Where(k => k.pass == wantPass && (wantFight < 0 || k.fight == wantFight)).ToList();
            if (candidates.Count == 0)
            {
                Console.WriteLine($"pass {wantPass} has no snapshot. fights/passes available: " +
                    string.Join(", ", passes.Keys.GroupBy(k => k.fight).Select(g => $"fight {g.Key}: {g.Min(x => x.pass)}..{g.Max(x => x.pass)}")));
                return 1;
            }
            chosen = candidates.OrderByDescending(k => passes[k].Fighters.Count).First();
        }
        else
        {
            chosen = anomalous.FirstOrDefault(a => passes.ContainsKey(a));
            if (!passes.ContainsKey(chosen)) chosen = passes.Keys.Last();
        }
        PassData pd = passes[chosen];
        Console.WriteLine($"REPLAY fight={chosen.fight} pass={chosen.pass} fighters={pd.Fighters.Count} " +
            $"anomalous=[{string.Join(",", anomalous.Take(10).Select(a => $"{a.fight}/{a.pass}"))}]");
        Execute(pd, chosen.fight, chosen.pass, logged);
        return 0;
    }

    internal static void Execute(PassData pd, int fight, int pass, Dictionary<(int fight, int pass, int id), int> logged)
    {
        ManagedChargeTargetPlanner.Tracing = true;
        var external = ManagedChargeTargetPlanner.ParseClaims(pd.Claims);
        var swaps = new ManagedChargeTargetPlanner.SwapMemory();
        var roster = pd.Fighters;
        ManagedChargeTargetPlanner.SeedOpenings(roster, external);
        var joints = ManagedChargeTargetPlanner.PlanJoint(roster.ToArray(), external, swaps, 0f);
        Console.WriteLine($"joint plans: {joints.Count} " + string.Join(" ", joints.Select(j => $"[{string.Join(",", j.AllIds)}]")));
        var picks = new Dictionary<int, int>();
        foreach (IGrouping<int, F> team in roster.GroupBy(f => f.Team).OrderBy(g => g.Key))
        {
            F[] members = team.OrderBy(f => f.Id).ToArray();
            external.TryGetValue(team.Key, out Dictionary<int, int> claims);
            int[] result = ManagedChargeTargetPlanner.Plan(members, claims ?? new Dictionary<int, int>(), swaps, 0f, recordSwaps: false);
            for (int i = 0; i < members.Length; i++) picks[members[i].Id] = result[i];
        }
        int mismatches = 0;
        foreach (F f in roster.OrderBy(f => f.Team).ThenBy(f => f.Id))
        {
            string match = "";
            if (logged.TryGetValue((fight, pass, f.Id), out int live))
            {
                bool same = live == picks[f.Id];
                if (!same) mismatches++;
                match = same ? $" live=#{live} OK" : $" live=#{live} MISMATCH";
            }
            Console.WriteLine($"  #{f.Id} team={f.Team} cur=#{f.Current} -> #{picks[f.Id]}{match}  held={(f.Held ? f.HeldReason ?? "?" : "-")} inc={(f.CurrentIncoming ? 1 : 0)}");
            Console.WriteLine($"      why={f.Why ?? "-"}");
            if (f.Rejects != null && f.Rejects.Count > 0)
                Console.WriteLine($"      rejects: {string.Join(" | ", f.Rejects)}");
        }
        Console.WriteLine($"replay mismatches vs live: {mismatches}");
    }

    // Used by the offline round-trip test.
    internal static List<F> RoundTrip(IEnumerable<F> fighters)
    {
        var result = new List<F>();
        foreach (F f in fighters)
        {
            if (!ManagedChargeTargetPlanner.TryParseFighter(ManagedChargeTargetPlanner.FormatFighter(f), out F back))
                throw new Exception("snapshot parse failed for #" + f.Id);
            result.Add(back);
        }
        return result;
    }
}
