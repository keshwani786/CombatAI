using System;
using System.Collections.Generic;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace CombatAI
{
    // Experiment: let NATIVE ride the horse.
    //
    // We do not touch speed, gait, momentum or turning. Each tick we give the
    // engine's own steering funnel a direction toward the point we want the
    // rider to reach, and native turns/accelerates/brakes the mount itself
    // (NativeSteerOverride detours the heading-command leaf; the engine still
    // rate-limits and integrates the turn).
    //
    // This is additive: it is OFF by default, it does not modify the managed
    // cav brain (CombatAiOverrideComponent.Cav.cs) and it does not change any
    // existing steering behaviour. Enable with `combatai.cavnative on`.
    //
    // Not a full point injection: the funnel takes a direction. A true point
    // write would be aiComp+0x2218, whose writer path is not verified for the
    // installed build, so this experiment stays on the verified channel.
    internal static class CavNativeRide
    {
        internal static bool Enabled;
        private static readonly Dictionary<int, (UIntPtr Chan, UIntPtr Ctx)> Channels =
            new Dictionary<int, (UIntPtr, UIntPtr)>();
        private static float _nextLogAt;
        private static int _logCount;
        private static int _registered, _skipped;

        // How far ahead of the target we aim: the same lead the managed charge
        // uses, so the comparison is about the channel, not about the aim.
        private const float LeadSeconds = 0.5f;
        private const int MaxLogs = 80;

        internal static void Tick(Mission mission)
        {
            if (!Enabled || mission == null) return;
            if (!NativeSteerOverride.EnsureArmed())
            {
                Enabled = false;
                CombatAiLog.Log("[CAVN] steer detour could not be armed; experiment disabled");
                return;
            }

            float now = mission.CurrentTime;
            bool log = now >= _nextLogAt;
            if (log) _nextLogAt = now + 1f;
            _registered = 0;
            _skipped = 0;

            foreach (Agent agent in mission.Agents)
            {
                if (agent == null || !agent.IsActive() || agent.Health <= 0f) continue;
                if (!agent.IsHuman || !agent.HasMount || agent.IsMainAgent || !agent.IsAIControlled) continue;

                Agent target = null;
                try { target = agent.GetTargetAgent(); } catch (Exception) { }
                Vec2 selfPos = agent.Position.AsVec2;
                Vec2 point;
                if (target != null && target.IsActive() && target.Health > 0f)
                {
                    Vec3 predicted = target.Position + target.Velocity * LeadSeconds;
                    point = predicted.AsVec2;
                }
                else
                {
                    Vec2 forward = agent.GetMovementDirection();
                    if (forward.LengthSquared < 0.0001f) continue;
                    point = selfPos + forward * 6f;
                }

                Vec2 dir = point - selfPos;
                float distance = dir.Length;
                if (distance < 0.1f) { _skipped++; continue; }
                dir = dir.Normalized();

                if (!Channels.TryGetValue(agent.Index, out (UIntPtr Chan, UIntPtr Ctx) channel))
                {
                    if (!NativeSteerOverride.ResolveChannel(agent, out UIntPtr chan, out UIntPtr ctx))
                    {
                        _skipped++;
                        continue;
                    }
                    Channels[agent.Index] = channel = (chan, ctx);
                }

                NativeSteerOverride.Register(channel.Chan, channel.Ctx, agent.Index, dir.x, dir.y);
                _registered++;

                if (log && _logCount < MaxLogs)
                {
                    _logCount++;
                    Agent mount = agent.MountAgent;
                    Vec2 mountHeading = mount != null ? mount.GetMovementDirection() : Vec2.Zero;
                    float mountSpeed = mount != null ? mount.MovementVelocity.y : 0f;
                    CombatAiLog.Log($"[CAVN] #{agent.Index} point=({point.x:F1},{point.y:F1}) " +
                        $"dist={distance:F1} dir=({dir.x:F2},{dir.y:F2}) " +
                        $"mountHdg=({mountHeading.x:F2},{mountHeading.y:F2}) mountSpd={mountSpeed:F1} " +
                        $"tgt=#{(target != null ? target.Index : -1)}");
                }
            }

            if (log && _logCount < MaxLogs)
            {
                _logCount++;
                CombatAiLog.Log($"[CAVN] registered={_registered} skipped={_skipped} " +
                    $"steerHits={NativeSteerOverride.RegisteredCount} armed={NativeSteerOverride.Armed}");
            }
        }

        internal static void Reset()
        {
            Enabled = false;
            Channels.Clear();
            _nextLogAt = 0f;
            _logCount = 0;
            _registered = _skipped = 0;
        }

        internal static string Status()
            => $"cavnative is {(Enabled ? "ON" : "OFF")}; armed={NativeSteerOverride.Armed} " +
               $"registeredNow={_registered} skipped={_skipped} channels={Channels.Count}";
    }
}
