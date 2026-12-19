using System;
using System.Collections.Generic;

namespace CombatAI
{
    // Engine-free perception/geometry shared by target selection and movement.
    internal static class ManagedGroupTactics
    {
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
            public readonly Point Forward;
            public readonly float Depth, Side, NearestAlly;
            public Frame(int group, int members, int left, int right, Point forward,
                float depth, float side, float nearestAlly, bool contact, bool rejoining)
            {
                Group = group; Members = members; Left = left; Right = right; Forward = forward;
                Depth = depth; Side = side; NearestAlly = nearestAlly;
                HasAllies = members > 1; Contact = contact; Rejoining = rejoining;
            }
            public Point Lateral => new Point(-Forward.Y, Forward.X);

            // Current neighbours define a moving interval, never a reserved slot.
            public Point Constrain(Point goal, bool dart, bool actionInFlight = false)
            {
                if (!HasAllies || actionInFlight || (!Contact && !Rejoining)) return goal;
                float d = Rejoining ? Depth - 0.8f
                    : Clamp(Point.Dot(goal, Forward), Depth - 1.2f, Depth + (dart ? 1.8f : 0.6f));
                float s = Rejoining ? Side : Clamp(Point.Dot(goal, Lateral), Side - 0.65f, Side + 0.65f);
                return Forward * d + Lateral * s;
            }

            public bool AllowsTarget(Point target, float reach, bool immediateThreat)
            {
                if (immediateThreat || !HasAllies || !Contact) return true;
                float targetDepth = Point.Dot(target, Forward);
                return !Rejoining && targetDepth <= Depth + 4.5f + reach && targetDepth >= Depth - 2.5f - reach
                    && Math.Abs(Point.Dot(target, Lateral) - Side) <= 2f + reach;
            }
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
                        Body? left = null, right = null;
                        float ownSide = Point.Dot(self.Position, lateral), leftSide = float.MinValue, rightSide = float.MaxValue;
                        foreach (Body ally in friends)
                        {
                            if (ally.Id == self.Id) continue;
                            nearest = Math.Min(nearest, (ally.Position - self.Position).Length);
                            float s = Point.Dot(ally.Position, lateral);
                            bool before = s < ownSide || (s == ownSide && ally.Id < self.Id);
                            if (before && s > leftSide) { left = ally; leftSide = s; }
                            if (!before && s < rightSide) { right = ally; rightSide = s; }
                        }
                        float side = left.HasValue && right.HasValue ? (leftSide + rightSide) * 0.5f
                            : left.HasValue ? leftSide + 1.15f : right.HasValue ? rightSide - 1.15f : ownSide;
                        bool returning = _rejoining.Contains(self.Id);
                        returning = nearest < float.MaxValue && nearest > (returning ? 3.5f : 6f);
                        if (returning) _rejoining.Add(self.Id); else _rejoining.Remove(self.Id);
                        int count = friends.Count + (friends.Exists(b => b.Id == self.Id) ? 0 : 1);
                        Frames[self.Id] = new Frame(friends[0].Id, count, left?.Id ?? -1, right?.Id ?? -1,
                            forward, depth, side, nearest, contact, returning);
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
    }
}
