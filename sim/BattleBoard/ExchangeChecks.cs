using System;
using System.Numerics;

namespace BattleBoard
{
    internal static class ExchangeChecks
    {
        public static int Run()
        {
            var world = new World();
            var a = new Fighter(1, 1, 10f, 10f);
            var b = new Fighter(2, 2, 11.35f, 10f) { IsPlayer = true };
            world.Agents.Add(a);
            world.Agents.Add(b);
            a.Committed = b.Id;

            a.PriorityMove = true;
            Exchange.Tick(world);
            Check(a.Combat.Phase == Exchange.Stage.Ready && !a.Combat.AimsSwing, "ready attack locked onto the swing");
            world.Now = 0.11f;
            Exchange.Tick(world);
            Check(a.Combat.Phase == Exchange.Stage.Hold && a.Combat.Releases == 0, "ready was not held before release");
            a.Face = new Vector2(0.866f, 0.5f);
            a.Combat.WillFeint = false;
            world.Now = a.Combat.ReleaseAt + 0.01f;
            Exchange.Tick(world);
            Check(a.Combat.Phase == Exchange.Stage.Aim && a.Combat.Releases == 0, "attack released before aligning");
            a.Face = Vector2.UnitX;
            world.Now += 0.05f;
            Exchange.Tick(world);
            Check(a.Combat.Phase == Exchange.Stage.Release && a.Combat.Releases == 1, "held attack did not release");
            world.Now = a.Combat.Until + 0.01f;
            Exchange.Tick(world);
            Check(a.Combat.Phase == Exchange.Stage.Recover && !a.Combat.AimsSwing, "release did not open a recovery interval");
            world.Now = a.Combat.Until + 0.01f;
            Exchange.Tick(world);
            Exchange.Tick(world);
            Check(a.Combat.Phase == Exchange.Stage.Approach && a.Combat.Attempts == 1,
                "recovery did not reserve time before the next attack");

            var c = new Fighter(3, 2, 11f, 10.6f);
            world.Agents.Add(c);
            world.Now = 2f;
            a.Combat.Phase = Exchange.Stage.Hold;
            a.Combat.AttackTarget = b.Id;
            a.Combat.Until = 2.8f;
            a.Combat.ReadySince = world.Now;
            c.Committed = a.Id;
            c.Face = Vector2.Normalize(a.Pos - c.Pos);
            c.Combat.Phase = Exchange.Stage.Release;
            c.Combat.AttackTarget = a.Id;
            c.Combat.Until = 2.2f;
            Exchange.Tick(world);
            Check(a.Combat.Phase == Exchange.Stage.Block && a.Combat.GuardAgainst == c.Id && a.Committed == b.Id,
                "a visible side release did not interrupt the hold without a retarget");
            Exchange.Tick(world);
            Check(a.Combat.Blocks == 1 && a.Face == Vector2.UnitX, "the same release started another block or snapped facing");

            world.Now = 3f;
            a.Combat.Phase = Exchange.Stage.Approach;
            a.Combat.NextAttackAt = 4f;
            c.Pos = new Vector2(8.8f, 10f);
            c.Face = Vector2.UnitX;
            c.Combat.Phase = Exchange.Stage.Release;
            c.Combat.Until = 3.2f;
            a.Combat.Phase = Exchange.Stage.Hold;
            a.Combat.ReadySince = world.Now;
            a.Combat.Until = 3.1f;
            Exchange.Tick(world);
            Check(a.Combat.IsReady && a.Combat.Blocks == 1 && a.Committed == b.Id,
                "rear awareness discarded the ready instead of allowing a turn with the attack held");

            world.Now = 5f;
            c.Alive = false;
            Exchange.Tick(world);
            Check(a.Combat.Phase == Exchange.Stage.Release && a.Combat.Releases == 2,
                "the held attack did not release when rear pressure cleared");
            a.Combat.Phase = Exchange.Stage.Hold;
            a.Combat.Until = 5.1f;
            b.Pos += new Vector2(1f, 0f);
            world.Now = a.Combat.Until + 0.01f;
            Exchange.Tick(world);
            Check(a.Combat.IsReady && a.Combat.Releases == 2, "a step out of range should keep the attack loaded, not release it");
            b.Pos += new Vector2(2f, 0f);
            Exchange.Tick(world);
            Check(a.Combat.Phase == Exchange.Stage.Recover && a.Combat.Releases == 2, "a lost target kept the attack loaded");

            world.Now = 8f;
            b.Pos = new Vector2(11.35f, 10f);
            a.Combat.Phase = Exchange.Stage.Hold;
            a.Combat.ReadySince = 7.8f;
            a.Combat.Until = world.Now;
            a.Combat.WillFeint = true;
            Exchange.Tick(world);
            Check(a.Combat.Phase == Exchange.Stage.Feint && !a.Combat.AimsSwing && a.Combat.Releases == 2,
                "the fake locked onto the swing or released a strike");
            CheckPlayerSupport();
            CheckCoveredHandoff();
            CheckLoadedInitiative();
            CheckDefenseChance();
            Console.WriteLine("Exchange checks passed: loaded initiative, free alignment, recovery, side block, range handoff, feint, 2v1 support, covered handoff, and latched 80% defense.");
            return 0;
        }

        private static void CheckLoadedInitiative()
        {
            foreach (Exchange.Stage stage in new[] { Exchange.Stage.Ready, Exchange.Stage.Hold, Exchange.Stage.Feint, Exchange.Stage.Aim })
            {
                var world = new World { Now = 10f };
                var actor = new Fighter(1, 1, 10f, 10f) { Committed = 3, Face = -Vector2.UnitX };
                var target = new Fighter(2, 2, 11.35f, 10f) { IsPlayer = true };
                var assigned = new Fighter(3, 2, 10f, 18f) { IsPlayer = true };
                actor.Combat.Phase = stage;
                actor.Combat.AttackTarget = target.Id;
                actor.Combat.Attempts = 1;
                actor.Combat.ReadySince = 0f;
                actor.Combat.ReleaseAt = actor.Combat.Until = 0.1f;
                world.Agents.AddRange(new[] { actor, target, assigned });
                var targeting = new Targeting();
                Movement.UpdateMap(world, actor);
                Check(Vector2.Dot(Vector2.Normalize(Facing.Desired(world, targeting, actor)), Vector2.UnitX) > 0.99f,
                    $"{stage} followed a new matrix target instead of keeping free attention on the loaded matchup");
                for (int i = 0; i < 4; i++)
                {
                    Exchange.Tick(world);
                    world.Now += 0.1f;
                }
                Check(actor.Combat.IsReady && !actor.Combat.AimsSwing && actor.Combat.Attempts == 1
                    && actor.Combat.AttackTarget == target.Id && actor.Combat.Releases == 0,
                    $"{stage} lost its loaded attack to a timeout, turn, or matrix change");
                actor.Face = Vector2.UnitX;
                world.Now += 0.1f;
                Exchange.Tick(world);
                Check(actor.Combat.Phase == Exchange.Stage.Release && actor.Combat.Attempts == 1
                    && actor.Combat.Releases == 1, $"{stage} rewound the attack instead of releasing after the turn");
            }

            var rangeWorld = new World { Now = 1f };
            var attacker = new Fighter(1, 1, 10f, 10f) { Committed = 2 };
            var far = new Fighter(2, 2, 15f, 10f) { IsPlayer = true };
            var near = new Fighter(3, 2, 11.35f, 10f) { IsPlayer = true };
            attacker.Combat.Phase = Exchange.Stage.Hold;
            attacker.Combat.AttackTarget = far.Id;
            attacker.Combat.Attempts = 1;
            rangeWorld.Agents.AddRange(new[] { attacker, far, near });
            Exchange.Tick(rangeWorld);
            Check(attacker.Combat.Phase == Exchange.Stage.Release && attacker.Combat.AttackTarget == near.Id
                && attacker.Combat.Attempts == 1 && attacker.Committed == far.Id,
                "a target leaving reach discarded the ready instead of redirecting it to a reachable enemy");
        }

        private static void CheckDefenseChance()
        {
            const int samples = 4096;
            int blocked = 0, freshDecisions = 0;
            for (int i = 0; i < samples; i++)
            {
                var world = new World();
                var defender = new Fighter(1, 1, 10f, 10f) { Committed = 2 };
                var attacker = new Fighter(2, 2, 11.35f, 10f) { Committed = 1 };
                defender.Combat.Phase = Exchange.Stage.Aim;
                defender.Combat.AttackTarget = attacker.Id;
                defender.Combat.Attempts = 1;
                attacker.Combat.Phase = Exchange.Stage.Release;
                attacker.Combat.AttackTarget = defender.Id;
                attacker.Combat.Attempts = i;
                attacker.Combat.Until = 1f;
                world.Agents.AddRange(new[] { defender, attacker });
                Exchange.Tick(world);
                bool guards = defender.Combat.Phase == Exchange.Stage.Block;
                if (guards) blocked++;
                world.Now = 0.05f;
                Exchange.Tick(world);
                Check((defender.Combat.Phase == Exchange.Stage.Block) == guards && defender.Combat.Blocks <= 1,
                    "a release re-rolled defense after its first decision");
                if (!guards)
                {
                    Check(defender.Combat.IsReady && defender.Combat.Attempts == 1,
                        "a missed defense roll discarded the attack despite no block being issued");
                    defender.Face = -Vector2.UnitX;
                    world.Now = 0.35f;
                    Exchange.Tick(world);
                    defender.Face = Vector2.UnitX;
                    world.Now = 0.6f;
                    Exchange.Tick(world);
                    Check(defender.Combat.IsReady && defender.Combat.Blocks == 0,
                        "looking away for more than 0.2s re-rolled the same incoming release");
                }
                world.Now = 1.05f;
                attacker.Combat.Phase = Exchange.Stage.Recover;
                attacker.Combat.Until = 2f;
                defender.Combat.Phase = Exchange.Stage.Hold;
                defender.Combat.Until = 10f;
                Exchange.Tick(world);
                attacker.Combat.Phase = Exchange.Stage.Release;
                attacker.Combat.Attempts++;
                attacker.Combat.Until = 1.5f;
                defender.Combat.Phase = Exchange.Stage.Aim;
                Exchange.Tick(world);
                if ((defender.Combat.Phase == Exchange.Stage.Block) != guards) freshDecisions++;
            }
            float rate = (float)blocked / samples;
            Check(rate > 0.78f && rate < 0.82f, $"defense probability drifted from 80%: {rate:P1}");
            Check(freshDecisions > 800, "ended releases kept their old defense decision on the next swing");
            Console.WriteLine($"Defense sampling: {blocked}/{samples} ({rate:P1}), with no per-frame re-roll.");
        }

        private static void CheckCoveredHandoff()
        {
            foreach (bool playerCover in new[] { true, false })
                foreach (Exchange.Stage stage in new[] { Exchange.Stage.Approach, Exchange.Stage.Ready, Exchange.Stage.Release })
                {
                    var world = new World { PlayerId = playerCover ? 1 : -1 };
                    var targeting = new Targeting();
                    targeting.Reset();
                    var support = new Fighter(1, 1, 11.4f, 11.25f)
                        { IsPlayer = playerCover, Committed = playerCover ? 4 : 3, CommittedAt = -5f };
                    var ally = new Fighter(2, 1, 10f, 10f) { Committed = 3, CommittedAt = -5f };
                    var covered = new Fighter(3, 2, 11.35f, 10f) { Committed = 2, CommittedAt = -5f };
                    var extra = new Fighter(4, 2, 10f, 8.7f) { Committed = 2, CommittedAt = -5f };
                    support.Face = Vector2.Normalize(covered.Pos - support.Pos);
                    extra.Face = Vector2.UnitY;
                    ally.Combat.Phase = stage;
                    ally.Combat.AttackTarget = covered.Id;
                    ally.Combat.ReadySince = world.Now;
                    ally.Combat.Until = 10f;
                    world.Agents.AddRange(new[] { support, ally, covered, extra });
                    Program.StepWorld(world, targeting, playerCover ? (Vector2.Zero, support.Face) : null,
                        1f / 60f, new string[8]);
                    if (stage == Exchange.Stage.Approach)
                        Check(ally.Committed == extra.Id && (!playerCover || covered.Committed == support.Id),
                            "the first targeting pass did not hand off an ally-covered opponent");
                    else
                        Check(ally.Committed == covered.Id && ally.Combat.AttackTarget == covered.Id,
                            $"the covered handoff cancelled or redirected a {stage} attack");
                }
        }

        private static void CheckPlayerSupport()
        {
            var world = new World();
            var targeting = new Targeting();
            targeting.Reset();
            var player = new Fighter(1, 1, 10f, 10f) { IsPlayer = true, Face = Vector2.UnitX };
            var enemy = new Fighter(2, 2, 11.35f, 10f) { Committed = player.Id, Face = -Vector2.UnitX };
            var helper = new Fighter(3, 1, 10.15f, 10.8f) { Face = Vector2.UnitX };
            world.Agents.AddRange(new[] { player, enemy, helper });
            world.PlayerId = player.Id;
            targeting.MaybeRunPass(world);
            Check(helper.Committed == enemy.Id, "the idle second attacker never got a matchup");
            enemy.Combat.NextAttackAt = 10f;
            for (int i = 0; i < 60 && helper.Combat.Releases == 0; i++)
            {
                world.Now = i / 30f;
                helper.Face = Vector2.Normalize(enemy.Pos - helper.Pos);
                Exchange.Tick(world);
            }
            Check(helper.Combat.Releases > 0 && helper.Combat.AttackTarget == enemy.Id,
                "the second attacker had a matchup but never released a swing");
        }

        private static void Check(bool valid, string message)
        {
            if (!valid) throw new InvalidOperationException(message);
        }
    }
}
