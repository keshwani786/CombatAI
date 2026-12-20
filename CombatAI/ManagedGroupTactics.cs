using System;
using System.Collections.Generic;

namespace CombatAI
{
    // Engine-free perception/geometry shared by target selection and movement.
    internal static class ManagedGroupTactics
    {
        internal const float RecoveryStop = 0.6f;
        private const float RejoinExit = 3.5f;
        private const float RejoinEnter = 6f;

        internal readonly struct Point
        {
            public readonly float X, Y;
            public Point(float x, float y) { X = x; Y = y; }
            public float Length => (float)Math.Sqrt(X * X + Y * Y);
            public Point Unit => Length > 0.001f ? this / Length : new Point(0f, 1f);
            public static Point operator +(Point a, Point b) => new Point(a.X + b.X, a.Y + b.Y);
            public static Point operator -(Point a, Point b) => new Point(a.X - b.X, a.Y - b.Y);
            public static Point operator *(Point a, float b) => new Point(a.X * b, a.Y * b);
            public static Point operator /(Point a, float b) => new Point(a.X / b, a.Y / b);
            public static float Dot(Point a, Point b) => a.X * b.X + a.Y * b.Y;
        }

        internal readonly struct Body
        {
            public readonly int Id, Team;
            public readonly Point Position;
            public readonly bool InFrontline;
            public Body(int id, int team, float x, float y, bool inFrontline = true)
            { Id = id; Team = team; Position = new Point(x, y); InFrontline = inFrontline; }
        }

        internal sealed class PlayerFocus
        {
            public int Target { get; private set; } = -1;
            private float _seenAt = -99f, _proposalAt;
            private int _proposal = -1;

            public void Clear() { Target = _proposal = -1; _seenAt = -99f; }

            public int Update(Point position, Point look, IList<Body> enemies, float now, int recentHit = -1)
            {
                int best = -1;
                float bestScore = float.MinValue, oldScore = float.MinValue;
                bool oldInRange = false, oldSeen = false;
                foreach (Body enemy in enemies)
                {
                    Point delta = enemy.Position - position;
                    float d = delta.Length;
                    if (d < 0.01f || d > 6f) continue;
                    float dot = look.Length > 0.001f ? Point.Dot(look.Unit, delta / d) : -1f;
                    bool seen = dot >= 0.65f || enemy.Id == recentHit;
                    float score = dot * 2f - d * 0.08f + (enemy.Id == recentHit ? 0.6f : 0f);
                    if (enemy.Id == Target) { oldInRange = true; oldSeen = seen; oldScore = score; }
                    if (seen && (score > bestScore || (score == bestScore && enemy.Id < best)))
                    { best = enemy.Id; bestScore = score; }
                }
                if (!oldInRange) Target = -1;
                if (oldSeen) _seenAt = now;
                if (best < 0)
                {
                    _proposal = -1;
                    if (now - _seenAt > 0.9f) Target = -1;
                    return Target;
                }
                if (best == Target || (Target >= 0 && oldSeen && bestScore < oldScore + 0.18f))
                { _proposal = -1; return Target; }
                if (Target < 0) { Target = best; _seenAt = now; _proposal = -1; return Target; }
                if (_proposal != best) { _proposal = best; _proposalAt = now; }
                if (now - _proposalAt >= 0.3f) { Target = best; _seenAt = now; _proposal = -1; }
                return Target;
            }
        }

        internal readonly struct Frame
        {
            public readonly bool HasAllies, Contact, Rejoining;
            public readonly int Group, Members, Left, Right;
            public readonly Point Forward, RecoveryGoal;
            public readonly float Depth, Side, NearestAlly;
            public Frame(int group, int members, int left, int right, Point forward,
                float depth, float side, float nearestAlly, bool contact, bool rejoining, Point recoveryGoal)
            {
                Group = group; Members = members; Left = left; Right = right; Forward = forward;
                Depth = depth; Side = side; NearestAlly = nearestAlly;
                HasAllies = members > 1; Contact = contact; Rejoining = rejoining;
                RecoveryGoal = recoveryGoal;
            }
            public Point Lateral => new Point(-Forward.Y, Forward.X);

            // Current neighbours define a moving interval, never a reserved slot.
            public Point Constrain(Point goal)
            {
                if (!HasAllies || !Contact || Rejoining) return goal;
                float d = Clamp(Point.Dot(goal, Forward), Depth - 1.2f, Depth + 1.8f);
                float s = Clamp(Point.Dot(goal, Lateral), Side - 0.65f, Side + 0.65f);
                return Forward * d + Lateral * s;
            }

            // Relax the lane only as much as needed to preserve the contact radius.
            public Point ContactGoal(Point goal, Point target, float radius)
            {
                if (!HasAllies || !Contact || Rejoining) return goal;
                return Within(Constrain(goal), target, radius);
            }

            // A group contact is not a reason to revoke the rest of the line's
            // targets. Only a genuinely separated fighter needs to regroup.
            public bool ShouldRecover(bool hasUrgentMatchup) => Rejoining && !hasUrgentMatchup;

            public Point Advance(Point position, Point towardEnemy, float step)
            {
                Point direction = towardEnemy.Unit;
                if (!HasAllies || Rejoining || Point.Dot(direction, Forward) <= 0f)
                    return position + direction * step;
                Point goal = position + direction * step;
                float side = Point.Dot(goal, Lateral);
                // Match the lane gradually and never pull the front backward.
                float lateralStep = Clamp(Side - side, -step * 0.35f, step * 0.35f);
                return goal + Lateral * lateralStep;
            }

            public Point FightGoal(Point position, Point target, float reach, bool needsSpace)
            {
                Point offset = target - position;
                float distance = offset.Length;
                if (distance < 0.01f) return position;
                if (needsSpace && distance < reach * 0.85f)
                {
                    Point back = target - offset.Unit * (reach * 1.15f);
                    if (!HasAllies || Rejoining || Point.Dot(position, Forward) > Depth - 0.65f)
                        return back;
                }
                if (distance > reach)
                {
                    Point goal = ContactGoal(target - offset.Unit * (reach * 0.7f), target, reach * 0.74f);
                    // A lane on the other side of the enemy is not a route through them.
                    if (Point.Dot(goal - target, offset) >= 0f)
                        goal = target - offset.Unit * (reach * 0.7f);
                    return goal;
                }
                if (!HasAllies || Rejoining) return position;

                // In reach, only repair meaningful drift. Do not
                // orbit or step out just because a periodic timer fired.
                float sideError = Side - Point.Dot(position, Lateral);
                float depthError = Depth - Point.Dot(position, Forward);
                float lateral = Math.Abs(sideError) > 0.9f ? Clamp(sideError, -0.55f, 0.55f) : 0f;
                float forward = Math.Abs(depthError) > 1.2f ? Clamp(depthError, -0.3f, 0.3f) : 0f;
                Point align = position + Lateral * lateral + Forward * forward;
                return (align - target).Length <= reach ? align : position;
            }
        }

        internal static bool CanGuard(bool releasing, bool ready, bool committedToDefender,
            float defenderDot, float attackerDot, float distance, float reach)
            => defenderDot >= 0.5f && distance <= reach + 0.25f
                && ((committedToDefender && (ready || releasing) && attackerDot >= 0.35f)
                    || (releasing && attackerDot >= 0.86f));

        internal static float LocalMatchupRange(float reach) => Math.Max(3.25f, 2f * reach);

        internal static Point CombatFacing(Point target, Point front, Point pressure, Point guard,
            bool attacking, bool closingIn)
        {
            if (attacking) return target;
            if (guard.Length > 0.001f) return guard;
            if (closingIn && target.Length > 0.001f)
            {
                // Keep the opponent inside the strict attack-start cone even
                // when the line or a secondary threat is well off to one side.
                Point aim = target.Unit;
                Point scan = pressure.Length > 0.001f ? pressure : front;
                Point across = new Point(-aim.Y, aim.X);
                float side = Point.Dot(across, scan);
                return (aim + across * Clamp(side, -0.55f, 0.55f)).Unit;
            }
            if (pressure.Length > 0.001f)
                return front.Length > 0.001f && Point.Dot(front, pressure) > 0f
                    ? (front + pressure).Unit : pressure;
            return front.Length > 0.001f ? front : target;
        }

        internal sealed class Frontline
        {
            private readonly Dictionary<int, Point> _axes = new Dictionary<int, Point>();
            private readonly Dictionary<int, bool> _contacts = new Dictionary<int, bool>();
            private readonly HashSet<int> _rejoining = new HashSet<int>();
            private readonly Dictionary<int, int> _preferred = new Dictionary<int, int>();
            private readonly Dictionary<int, float> _changedAt = new Dictionary<int, float>();
            public readonly Dictionary<int, Frame> Frames = new Dictionary<int, Frame>();

            public void Clear()
            {
                _axes.Clear(); _contacts.Clear(); _rejoining.Clear();
                _preferred.Clear(); _changedAt.Clear(); Frames.Clear();
            }

            public void Update(IList<Body> bodies, float now, Func<int, int, bool> hostile = null)
            {
                hostile ??= (a, b) => a != b;
                var live = new HashSet<int>();
                var groups = new List<List<Body>>();
                var visited = new HashSet<int>();
                var ordered = new List<Body>(bodies);
                ordered.Sort((a, b) => a.Id.CompareTo(b.Id));
                foreach (Body seed in ordered)
                {
                    if (!seed.InFrontline) continue;
                    live.Add(seed.Id);
                    if (!visited.Add(seed.Id)) continue;
                    var group = new List<Body> { seed };
                    for (int i = 0; i < group.Count; i++)
                        foreach (Body b in ordered)
                            if (b.InFrontline && b.Team == seed.Team && !visited.Contains(b.Id)
                                && (b.Position - group[i].Position).Length <= 7f)
                            { visited.Add(b.Id); group.Add(b); }
                    group.Sort((a, b) => a.Id.CompareTo(b.Id));
                    groups.Add(group);
                }
                Frames.Clear();
                foreach (List<Body> own in groups)
                {
                    List<Body> friends = own;
                    if (own.Count == 1)
                    {
                        Body self = own[0];
                        float best = float.MaxValue;
                        List<Body> previous = null;
                        float previousCost = float.MaxValue;
                        foreach (List<Body> candidate in groups)
                        {
                            if (candidate == own || candidate[0].Team != self.Team) continue;
                            float distance = (Centre(candidate) - self.Position).Length;
                            float cost = distance / (float)Math.Sqrt(Math.Min(6, candidate.Count));
                            if (cost < best) { best = cost; friends = candidate; }
                            if (_preferred.TryGetValue(self.Id, out int anchor)
                                && candidate.Exists(b => b.Id == anchor)) { previous = candidate; previousCost = cost; }
                        }
                        if (previous != null && friends != previous
                            && (now - (_changedAt.TryGetValue(self.Id, out float at) ? at : -99f) < 3f
                                || best > previousCost * 0.7f))
                            friends = previous;
                        int key = friends[0].Id;
                        if (!_preferred.TryGetValue(self.Id, out int old) || old != key) _changedAt[self.Id] = now;
                        _preferred[self.Id] = key;
                    }
                    Point centre = Centre(friends), enemyCentre = new Point();
                    float nearestEnemy = float.MaxValue;
                    int enemyCount = 0;
                    foreach (Body enemy in ordered)
                        if (hostile(own[0].Team, enemy.Team))
                            nearestEnemy = Math.Min(nearestEnemy, (enemy.Position - centre).Length);
                    foreach (Body enemy in ordered)
                    {
                        if (!hostile(own[0].Team, enemy.Team)) continue;
                        float d = (enemy.Position - centre).Length;
                        if (d > nearestEnemy + 8f) continue;
                        enemyCentre += enemy.Position; enemyCount++;
                    }
                    Point forward = enemyCount > 0 ? (enemyCentre / enemyCount - centre).Unit : new Point(0f, 1f);
                    bool priorContact = false, haveAxis = false;
                    foreach (Body member in friends)
                    {
                        if (_axes.TryGetValue(member.Id, out Point axis) && !haveAxis)
                        { forward = axis; haveAxis = true; }
                        priorContact |= _contacts.TryGetValue(member.Id, out bool c) && c;
                    }
                    float closest = float.MaxValue;
                    foreach (Body member in friends)
                        foreach (Body enemy in ordered)
                            if (hostile(member.Team, enemy.Team))
                                closest = Math.Min(closest, (member.Position - enemy.Position).Length);
                    bool contact = closest <= (priorContact ? 8f : 6f);
                    if (!contact && enemyCount > 0 && (enemyCentre / enemyCount - centre).Length > 2f)
                        forward = (enemyCentre / enemyCount - centre).Unit;
                    Point lateral = new Point(-forward.Y, forward.X);
                    var depths = new List<float>();
                    foreach (Body b in friends) depths.Add(Point.Dot(b.Position, forward));
                    depths.Sort();
                    float depth = depths[depths.Count / 2];
                    foreach (Body self in own)
                    {
                        float nearest = float.MaxValue;
                        Point nearestAlly = self.Position;
                        Body? left = null, right = null;
                        float ownSide = Point.Dot(self.Position, lateral), leftSide = float.MinValue, rightSide = float.MaxValue;
                        foreach (Body ally in friends)
                        {
                            if (ally.Id == self.Id) continue;
                            float distance = (ally.Position - self.Position).Length;
                            if (distance < nearest)
                            {
                                nearest = distance;
                                nearestAlly = ally.Position;
                            }
                            float s = Point.Dot(ally.Position, lateral);
                            bool before = s < ownSide || (s == ownSide && ally.Id < self.Id);
                            if (before && s > leftSide) { left = ally; leftSide = s; }
                            if (!before && s < rightSide) { right = ally; rightSide = s; }
                        }
                        float side = left.HasValue && right.HasValue ? (leftSide + rightSide) * 0.5f
                            : left.HasValue ? leftSide + 1.15f : right.HasValue ? rightSide - 1.15f : ownSide;
                        bool returning = _rejoining.Contains(self.Id);
                        returning = nearest < float.MaxValue && nearest > (returning ? RejoinExit : RejoinEnter);
                        if (returning) _rejoining.Add(self.Id); else _rejoining.Remove(self.Id);
                        int count = friends.Count + (friends.Exists(b => b.Id == self.Id) ? 0 : 1);
                        Point recovery = forward * (depth - 0.8f) + lateral * side;
                        // Leave a margin inside the exit radius even at the movement stop tolerance.
                        if (returning) recovery = Within(recovery, nearestAlly, RejoinExit - RecoveryStop - 0.1f);
                        Frames[self.Id] = new Frame(friends[0].Id, count, left?.Id ?? -1, right?.Id ?? -1,
                            forward, depth, side, nearest, contact, returning, recovery);
                        _axes[self.Id] = forward; _contacts[self.Id] = contact;
                    }
                }
                Prune(_axes, live); Prune(_contacts, live); Prune(_preferred, live); Prune(_changedAt, live);
                _rejoining.RemoveWhere(id => !live.Contains(id));
            }
        }

        private static Point Centre(List<Body> group)
        {
            Point sum = new Point();
            foreach (Body b in group) sum += b.Position;
            return sum / group.Count;
        }
        private static void Prune<T>(Dictionary<int, T> map, HashSet<int> live)
        {
            var gone = new List<int>();
            foreach (int id in map.Keys) if (!live.Contains(id)) gone.Add(id);
            foreach (int id in gone) map.Remove(id);
        }
        private static float Clamp(float value, float min, float max) => Math.Max(min, Math.Min(max, value));

        private static Point Within(Point point, Point centre, float radius)
        {
            Point offset = point - centre;
            float distance = offset.Length;
            return distance > radius ? centre + offset * (radius / distance) : point;
        }
    }
}
