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
            Check(a.Combat.Phase == Exchange.Stage.Recover && a.Combat.Blocks == 1 && a.Committed == b.Id,
                "rear threat did not cancel the hold safely without an invisible block or retarget");

            world.Now = 5f;
            c.Alive = false;
            Exchange.Tick(world);
            Check(a.Combat.IsReady, "the fighter did not try again after the cooldown");
            b.Pos += new Vector2(1f, 0f);
            world.Now = a.Combat.Until + 0.01f;
            Exchange.Tick(world);
            Check(a.Combat.IsReady && a.Combat.Releases == 1, "a step out of range should keep the attack loaded, not release it");
            b.Pos += new Vector2(2f, 0f);
            Exchange.Tick(world);
            Check(a.Combat.Phase == Exchange.Stage.Recover && a.Combat.Releases == 1, "a lost target kept the attack loaded");

            world.Now = 8f;
            b.Pos = new Vector2(11.35f, 10f);
            a.Combat.Phase = Exchange.Stage.Hold;
            a.Combat.ReadySince = 7.8f;
            a.Combat.Until = world.Now;
            a.Combat.WillFeint = true;
            Exchange.Tick(world);
            Check(a.Combat.Phase == Exchange.Stage.Feint && !a.Combat.AimsSwing && a.Combat.Releases == 1,
                "the fake locked onto the swing or released a strike");
            CheckPlayerSupport();
            Console.WriteLine("Exchange checks passed: free loading, release alignment, recovery, side block, rear cancel, range recheck, feint, and 2v1 player support.");
            return 0;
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
