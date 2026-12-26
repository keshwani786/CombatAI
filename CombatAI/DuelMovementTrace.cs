using System;
using System.Text;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace CombatAI
{
    internal sealed class DuelMovementTrace
    {
        private const float Diagonal = 0.70710678f;
        private const float StepSeconds = 0.5f;
        private const float RestSeconds = 0.55f;
        private static readonly (string Name, float Seconds, float Yaw, Vec2 Input)[] Trials =
        {
            ("settle", 0.60f, 0f, Vec2.Zero),
            ("turn45", 1.50f, 45f, Vec2.Zero),
            ("turn90", 1.50f, -45f, Vec2.Zero),
            ("turn180", 2f, 135f, Vec2.Zero),
            ("forward", StepSeconds, 135f, new Vec2(0f, 1f)),
            ("back", StepSeconds, 135f, new Vec2(0f, -1f)),
            ("left", StepSeconds, 135f, new Vec2(-1f, 0f)),
            ("right", StepSeconds, 135f, new Vec2(1f, 0f)),
            ("forward-left", StepSeconds, 135f, new Vec2(-Diagonal, Diagonal)),
            ("back-right", StepSeconds, 135f, new Vec2(Diagonal, -Diagonal)),
            ("forward-right", StepSeconds, 135f, new Vec2(Diagonal, Diagonal)),
            ("back-left", StepSeconds, 135f, new Vec2(-Diagonal, -Diagonal)),
            ("turn-and-step", StepSeconds, 90f, new Vec2(Diagonal, Diagonal))
        };

        private readonly StringBuilder _log = new StringBuilder();
        private readonly int _agentIndex;
        private float _start, _lastTime, _phaseStart, _baseYaw, _phaseStartLook, _phaseStartMove;
        private Vec3 _lastPosition, _phasePosition;
        private int _samples, _trialIndex;
        private bool _resting;

        private Agent Subject { get; }
        internal float RequestedAt { get; }
        internal string EndReason { get; set; }

        internal DuelMovementTrace(Agent agent, float now)
        {
            Subject = agent;
            RequestedAt = now;
            _agentIndex = agent.Index;
            int athletics = agent.Character?.GetSkillValue(DefaultSkills.Athletics) ?? -1;
            _log.AppendLine($"[MOVEINFO] begin agent=#{_agentIndex} name={agent.Name} athletics={athletics} mode=automatic " +
                "angles=world_degrees_from_+X displacement=world_m");
        }

        internal bool Tick(float now, out Vec2 heading, out Vec2 input)
        {
            heading = input = Vec2.Zero;
            if (EndReason != null) return false;

            Vec3 pos = Subject.Position;
            float look = Yaw(Subject.LookDirection.AsVec2);
            float moveYaw = Yaw(Subject.GetMovementDirection());
            float body = Yaw(Subject.Frame.rotation.f.AsVec2);
            Agent.ActionStage stage = Subject.GetCurrentActionStage(1);
            if (_samples == 0)
            {
                _baseYaw = float.IsNaN(moveYaw) ? body : moveYaw;
                if (float.IsNaN(_baseYaw))
                {
                    EndReason = "no movement heading";
                    return false;
                }
                _start = _lastTime = _phaseStart = now;
                _phasePosition = _lastPosition = pos;
                _phaseStartLook = look;
                _phaseStartMove = moveYaw;
            }

            var trial = Trials[_trialIndex];
            float elapsed = now - _phaseStart;
            bool ready = _trialIndex != 0 || stage == Agent.ActionStage.None;
            bool advance = elapsed >= (_resting ? RestSeconds : trial.Seconds) && ready;
            // Read the previous command's displacement before driving the next one.
            if (_samples == 0 || advance || now - _lastTime >= 0.008f)
            {
                Vec3 delta = pos - _lastPosition;
                Vec2 observed = Subject.MovementInputVector;
                float requestedYaw = Wrap(_baseYaw + trial.Yaw);
                string phase = _resting ? $"rest-{trial.Name}" : trial.Name;
                _log.AppendLine(FormattableString.Invariant(
                    $"[MOVEINFO] t={now - _start:F4} dt={now - _lastTime:F4} phase={phase} pos=({pos.x:F3},{pos.y:F3},{pos.z:F3}) dp=({delta.x:F4},{delta.y:F4},{delta.z:F4}) input=({observed.x:F3},{observed.y:F3}) steer={requestedYaw:F2} look={look:F2} moveYaw={moveYaw:F2} body={body:F2} walk={Subject.WalkMode} stage={stage}"));
                _lastTime = now;
                _lastPosition = pos;
                _samples++;
            }

            if (_trialIndex == 0 && elapsed >= 2.5f && !ready)
            {
                EndReason = "could not settle into idle";
                return false;
            }

            if (advance)
            {
                if (!_resting)
                {
                    Vec2 displacement = (pos - _phasePosition).AsVec2;
                    _log.AppendLine(FormattableString.Invariant(
                        $"[MOVEINFO] result phase={trial.Name} seconds={elapsed:F4} distance={displacement.Length:F3} dx={displacement.x:F3} dy={displacement.y:F3} dLook={Wrap(look - _phaseStartLook):F1} dMoveYaw={Wrap(moveYaw - _phaseStartMove):F1}"));
                }

                if (!_resting && trial.Input.LengthSquared > 0f && _trialIndex < Trials.Length - 1)
                    _resting = true;
                else
                {
                    _resting = false;
                    if (++_trialIndex == Trials.Length)
                    {
                        EndReason = "complete";
                        return false;
                    }
                    trial = Trials[_trialIndex];
                }
                _phaseStart = now;
                _phasePosition = pos;
                _phaseStartLook = look;
                _phaseStartMove = moveYaw;
            }

            float angle = (_baseYaw + trial.Yaw) * (MathF.PI / 180f);
            heading = new Vec2(MathF.Cos(angle), MathF.Sin(angle));
            input = _resting ? Vec2.Zero : trial.Input;
            return true;
        }

        internal void Flush(string reason)
        {
            // One write after capture so per-sample file IO does not affect the trace.
            _log.Append(FormattableString.Invariant(
                $"[MOVEINFO] end agent=#{_agentIndex} samples={_samples} seconds={_lastTime - _start:F3} reason={reason}"));
            CombatAiLog.Log(_log.ToString());
        }

        private static float Yaw(Vec2 direction)
            => direction.LengthSquared > 0.000001f
                ? MathF.Atan2(direction.y, direction.x) * (180f / MathF.PI)
                : float.NaN;

        private static float Wrap(float degrees)
        {
            degrees %= 360f;
            return degrees > 180f ? degrees - 360f : degrees < -180f ? degrees + 360f : degrees;
        }
    }
}
