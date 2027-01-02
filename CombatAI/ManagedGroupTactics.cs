using System;
using System.Collections.Generic;

namespace CombatAI
{
    // Engine-free perception/geometry shared by target selection and movement.
    internal static class ManagedGroupTactics
    {
        internal const float RecoveryStop = 0.6f;
        // Grouping means "close enough to actually fight together": a few
        // steps of mutual support, roughly twice the in-line spacing. Beyond
        // this, agents are single entities, not a group.
        internal const float GroupChainRange = 4f;
        // A member this far behind/ahead of the local line's median depth is a
        // formation outlier: still a group member, but not part of the line --
        // it neither bridges line holes nor shapes the line of contact.
        internal const float FormationDepthTol = 1.6f;
        // A lateral gap this wide between consecutive in-formation members is
        // a hole in the line: the line is broken there and the two sides are
        // separate effective groups (in-line spacing is ~1.15-1.6m).
        internal const float LineHoleGap = 2.3f;
        private const float FormationFacingDot = 0.5f;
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
            public readonly int Group;
            public readonly bool InFormation;
            public readonly Point Facing;
            public readonly bool SuperEffective;
            public Body(int id, int team, float x, float y, bool inFrontline = true, int group = -1, bool inFormation = true)
            { Id = id; Team = team; Position = new Point(x, y); InFrontline = inFrontline; Group = group; InFormation = inFormation; Facing = new Point(); SuperEffective = false; }
            public Body(int id, int team, float x, float y, float faceX, float faceY, int group = -1, bool inFormation = true,
                bool superEffective = false, bool inFrontline = true)
            { Id = id; Team = team; Position = new Point(x, y); InFrontline = inFrontline; Group = group; InFormation = inFormation; Facing = new Point(faceX, faceY); SuperEffective = superEffective; }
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
            public readonly int Core;
            public readonly bool InFormation;
            public Frame(int group, int members, int left, int right, Point forward,
                float depth, float side, float nearestAlly, bool contact, bool rejoining, Point recoveryGoal, int core = -1, bool inFormation = true)
            {
                InFormation = inFormation;
                Core = core < 0 ? group : core;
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
                    Point goal = ContactGoal(target - offset.Unit * (reach * 0.8f), target, reach * 0.84f);
                    // A lane on the other side of the enemy is not a route through them.
                    if (Point.Dot(goal - target, offset) >= 0f)
                        goal = target - offset.Unit * (reach * 0.8f);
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

        internal const float ExchangeRecoverSeconds = 0.15f;
        internal const float QuickAttackHoldSeconds = 0.05f;
        internal const float HoldBiteAfterSeconds = 0.35f;
        internal const float HoldBiteChance = 0.65f;
        internal const float HoldBiteGuardSeconds = 0.45f;
        internal const float FeintBiteChance = 0.55f;
        internal const float FeintShare = 0.30f;
        internal const float HeldShare = 0.35f;
        internal const float LongHoldCap = 1.2f;
        internal const float TemporarySideSurprise = 0.12f;
        internal static bool GroupUsesHeldAttack(double roll) => roll >= 0.55;
        internal static float NormalAttackHold(float roll) => 0.15f + roll * 0.25f;
        internal static float LongAttackHold(float roll) => 0.5f + roll * 0.7f;

        internal static bool CanGuard(bool releasing, bool ready, bool committedToDefender,
            float defenderDot, float attackerDot, float distance, float reach)
            => defenderDot >= 0.5f && distance <= reach + 0.25f
                && ((committedToDefender && (ready || releasing) && attackerDot >= 0.35f)
                    || (releasing && attackerDot >= 0.86f));

        internal static float LocalMatchupRange(float reach) => Math.Max(3.25f, 2f * reach);

        internal const float GroupReleaseAimDot = 0.9f;
        internal const float GroupReleaseAimSeconds = 0.45f;
        internal const float GroupBlockChance = 0.80f;
        // Loading, holding and feinting are free (a block cancels them), so
        // they may start and stay loaded from farther out than a release.
        internal const float GroupStartReach = 1.35f;
        internal const float GroupHoldReach = 1.6f;

        internal static float GroupResetSeconds(int id) => 0.3f + (id % 11) * 0.025f;

        // Is this enemy open to a strike from me? facingDot is how squarely
        // it looks at me. A guard raised elsewhere, a swing at somebody else
        // or simply looking away all leave my line uncovered.
        internal static bool Opening(bool guarding, bool attacking, bool aimedAtMe, float facingDot)
            => guarding ? facingDot < 0.6f
                : !aimedAtMe && facingDot < (attacking ? 0.6f : 0.25f);

        // Scales the pause between attacks: press an open enemy, stay patient
        // while two or more swings are loaded at me.
        internal static float Tempo(int swingsAtMe, bool opening)
            => swingsAtMe >= 2 ? 1.5f : opening ? 0.35f : swingsAtMe == 0 ? 0.6f : 1f;

        internal static float GroupStandoff(float reach, bool pushing)
            => reach * (pushing ? 0.8f : 0.89f);

        internal static float GroupAttentionScore(float distance, float range, float viewDot, bool aimed,
            float closingSpeed, float enemyDot, bool dangerousRelease)
        {
            if (distance <= 0.01f || distance > range) return float.NegativeInfinity;
            bool active = aimed || dangerousRelease || closingSpeed > 0.35f && enemyDot > 0.55f;
            if (!active && distance > 0.65f * range) return float.NegativeInfinity;
            return (1f - distance / range) * 1.2f + (1f - viewDot) * 0.3f
                + (dangerousRelease ? 4f : active ? 0f : -0.5f);
        }

        internal static bool GroupViewSafe(Point facing, Point aim, Point pressure)
            => pressure.Length <= 0.001f
                || (Point.Dot(facing.Unit, pressure.Unit) >= 0.17f && Point.Dot(aim.Unit, pressure.Unit) >= 0.17f);

        internal static Point CombatFacing(Point view, Point target, Point front, Point pressure, Point guard,
            bool attacking, bool closingIn, bool urgent = false)
        {
            if (attacking) return target;
            if (guard.Length > 0.001f) return IncludeInView(view, guard, 0.55f);
            if (urgent && pressure.Length > 0.001f) return pressure.Unit;
            if (!closingIn || target.Length < 0.001f)
                return pressure.Length > 0.001f ? IncludeInView(view, pressure, 0.3f)
                    : front.Length > 0.001f ? front : target;

            Point aim = target.Unit;
            if (pressure.Length < 0.001f) return aim;
            Point threat = pressure.Unit;
            // Opposite-side pressure is a footwork problem. Keep the present
            // watch instead of oscillating between two impossible bearings.
            if (Point.Dot(aim, threat) < -0.25f)
                return view.Length > 0.001f && Math.Max(Point.Dot(view.Unit, aim), Point.Dot(view.Unit, threat)) >= 0.3f
                    ? view.Unit : IncludeInView(view, aim, 0.65f);
            Point covered = IncludeInView(view, aim, 0.65f);
            Point glance = IncludeInView(covered, threat, 0.28f);
            return Point.Dot(glance, aim) >= 0.5f ? glance : covered;
        }

        private static Point IncludeInView(Point view, Point bearing, float edge)
        {
            Point aim = bearing.Unit;
            if (view.Length < 0.001f) return aim;
            Point current = view.Unit;
            float dot = Point.Dot(current, aim);
            if (dot >= edge) return current;
            Point side = current - aim * dot;
            if (side.Length < 0.001f) return aim;
            // Go just inside the usable cone, not all the way to its center.
            float inset = Math.Min(0.96f, edge + 0.08f);
            return aim * inset + side.Unit * (float)Math.Sqrt(1f - inset * inset);
        }

        // A segment of the line of contact: where the two sides actually meet.
        // Points are ordered along the segment so it can be drawn or walked as
        // a polyline -- a border that bends with the melee, not a fitted ruler.
        internal readonly struct ContactSegment
        {
            public readonly Point[] Points;
            public readonly int Pairs;
            public ContactSegment(Point[] points, int pairs) { Points = points; Pairs = pairs; }
        }

        // Geometric line-of-contact perception. Collect the midpoints of every
        // hostile pair within `range` (actual fighting contact), chain-cluster
        // them so separate melees produce separate segments, then order each
        // cluster along its principal axis. Sparse extremes are trimmed -- the
        // border follows the majority of the fighting, not a straying outlier
        // pair -- and the perpendicular positions are smoothed so the line
        // bends gently instead of zigzagging. Pure geometry: no combat state
        // needed, so the whiteboard and the mod see the same thing.
        // One confrontation between two opposing groups.
        internal sealed class Clash
        {
            public int GroupA, GroupB;
            public readonly List<Point> Midpoints = new List<Point>();
        }

        internal static List<Clash> Clashes(IList<Body> bodies, Func<int, int, bool> hostile, float range = 3f,
            Func<int, int, bool> fighting = null)
        {
            hostile ??= (a, b) => a != b;
            var result = new List<Clash>();
            var byKey = new Dictionary<long, Clash>();
            for (int i = 0; i < bodies.Count; i++)
                for (int j = i + 1; j < bodies.Count; j++)
                {
                    if (!hostile(bodies[i].Team, bodies[j].Team)) continue;
                    if ((bodies[j].Position - bodies[i].Position).Length > range) continue;
                    if (!bodies[i].InFormation || !bodies[j].InFormation) continue;
                    // the line of contact is a MAJOR-fight concept: only the
                    // super effective fragments fight it. Everything else is a
                    // local group fight.
                    if (!bodies[i].SuperEffective || !bodies[j].SuperEffective) continue;
                    // the border is where the groups FIGHT: mere proximity across
                    // a hole or behind the line is not an engagement
                    if (fighting != null && !fighting(bodies[i].Id, bodies[j].Id) && !fighting(bodies[j].Id, bodies[i].Id))
                        continue;
                    // facing matters along with position: a pair counts only when
                    // they actually face each other. Zero facing = unknown (tests,
                    // headless callers) and the rule is not applied.
                    if (bodies[i].Facing.Length > 0.01f && bodies[j].Facing.Length > 0.01f)
                    {
                        Point itoJ = (bodies[j].Position - bodies[i].Position).Unit;
                        if (Point.Dot(bodies[i].Facing.Unit, itoJ) < 0.3f) continue;
                        if (Point.Dot(bodies[j].Facing.Unit, itoJ * -1f) < 0.3f) continue;
                    }
                    int ga = bodies[i].Group, gb = bodies[j].Group;
                    long lo2 = Math.Min(ga, gb), hi2 = Math.Max(ga, gb);
                    long key = lo2 * 100000L + hi2;
                    if (!byKey.TryGetValue(key, out Clash clash))
                    {
                        clash = new Clash { GroupA = (int)lo2, GroupB = (int)hi2 };
                        byKey[key] = clash; result.Add(clash);
                    }
                    clash.Midpoints.Add((bodies[i].Position + bodies[j].Position) * 0.5f);
                }
            return result;
        }

        internal static List<ContactSegment> ContactLines(IList<Body> bodies,
            Func<int, int, bool> hostile, float range = 3f, float chain = 5f)
        {
            var result = new List<ContactSegment>();
            foreach (Clash clash in Clashes(bodies, hostile, range))
            {
                ContactSegment seg = StraightBorder(clash.Midpoints);
                if (seg.Points != null) result.Add(seg);
            }
            return result;
        }

        // The line of contact is a STRAIGHT dividing line between two fighting
        // groups: least-squares fit through the engagement midpoints, end-
        // trimmed against outliers so one stray pair cannot stretch it.
        internal static ContactSegment StraightBorder(List<Point> points)
        {
            if (points.Count == 0) return new ContactSegment(null, 0);
            if (points.Count == 1)
            {
                return new ContactSegment(new[] { points[0] }, 1);
            }
            Point centre = new Point();
            foreach (Point p in points) centre += p;
            centre /= points.Count;
            // principal axis of the midpoint scatter
            float sxx = 0, sxy = 0, syy = 0;
            foreach (Point p in points)
            {
                Point d = p - centre;
                sxx += d.X * d.X; sxy += d.X * d.Y; syy += d.Y * d.Y;
            }
            float theta = 0.5f * (float)Math.Atan2(2f * sxy, sxx - syy);
            var axis = new Point((float)Math.Cos(theta), (float)Math.Sin(theta));
            var proj = new List<float>();
            foreach (Point p in points) proj.Add(Point.Dot(p - centre, axis));
            proj.Sort();
            // trim endpoint outliers separated from the dense core
            int lo = 0, hi = proj.Count - 1;
            if (proj.Count >= 4)
            {
                var gaps = new List<float>();
                for (int i = 1; i < proj.Count; i++) gaps.Add(proj[i] - proj[i - 1]);
                gaps.Sort();
                float medianGap = Math.Max(gaps[gaps.Count / 2], 0.4f);
                while (hi - lo >= 3 && proj[lo + 1] - proj[lo] > medianGap * 2.5f) lo++;
                while (hi - lo >= 3 && proj[hi] - proj[hi - 1] > medianGap * 2.5f) hi--;
            }
            var line = new[] { centre + axis * proj[lo], centre + axis * proj[hi] };
            return new ContactSegment(line, points.Count);
        }

        internal sealed class Frontline
        {
            private readonly Dictionary<int, Point> _axes = new Dictionary<int, Point>();
            private readonly Dictionary<int, bool> _contacts = new Dictionary<int, bool>();
            private readonly HashSet<int> _rejoining = new HashSet<int>();
            private readonly Dictionary<int, int> _preferred = new Dictionary<int, int>();
            private readonly Dictionary<int, float> _changedAt = new Dictionary<int, float>();
            public readonly Dictionary<int, Frame> Frames = new Dictionary<int, Frame>();
            // effective-group perception: which fragment each agent belongs to,
            // fragment sizes, which GROUPS have a super effective fragment
            // (one bigger than all others combined), which are complete.
            public readonly Dictionary<int, int> EffectiveOf = new Dictionary<int, int>();
            public readonly Dictionary<int, int> EffectiveSize = new Dictionary<int, int>();
            public readonly Dictionary<int, Point> EffectiveForward = new Dictionary<int, Point>();
            public readonly HashSet<int> SuperGroups = new HashSet<int>();
            public readonly Dictionary<int, int> SuperEffectiveKey = new Dictionary<int, int>();
            public readonly HashSet<int> CompleteGroups = new HashSet<int>();

            // Unlike the movement frame, a formation has no remembered forward.
            // Seed local lines from nearby teammates facing the same way now.
            private void DetectFormations(List<List<Body>> groups, List<Body> ordered, Func<int, int, bool> hostile)
            {
                ClearFormations();
                foreach (List<Body> group in groups)
                {
                    if (group.Count < 2) continue;
                    Point fallback = group.Exists(b => b.Facing.Length <= 0.01f)
                        ? TowardNearbyEnemies(group, ordered, hostile) : default;
                    var headings = new Point[group.Count];
                    for (int i = 0; i < group.Count; i++)
                        headings[i] = group[i].Facing.Length > 0.01f ? group[i].Facing.Unit : fallback;

                    var seen = new bool[group.Count];
                    int biggest = 0, biggestKey = -1, formedCount = 0;
                    for (int seed = 0; seed < group.Count; seed++)
                    {
                        if (seen[seed] || headings[seed].Length <= 0.01f) continue;
                        seen[seed] = true;
                        var neighbors = new List<int> { seed };
                        Point forward = new Point();
                        for (int k = 0; k < neighbors.Count; k++)
                        {
                            int i = neighbors[k];
                            forward += headings[i];
                            for (int j = seed + 1; j < group.Count; j++)
                            {
                                if (seen[j] || Point.Dot(headings[i], headings[j]) < FormationFacingDot) continue;
                                Point offset = group[j].Position - group[i].Position;
                                if (Point.Dot(offset, offset) > GroupChainRange * GroupChainRange) continue;
                                Point pairForward = (headings[i] + headings[j]).Unit;
                                if (Math.Abs(Point.Dot(offset, pairForward)) > FormationDepthTol) continue;
                                seen[j] = true;
                                neighbors.Add(j);
                            }
                        }

                        if (neighbors.Count < 2 || forward.Length <= 0.01f) continue;
                        forward = forward.Unit;
                        Point lateral = new Point(-forward.Y, forward.X);
                        var formed = new List<(int id, float depth, float side)>();
                        var depths = new List<float>();
                        foreach (int i in neighbors)
                        {
                            if (Point.Dot(headings[i], forward) < FormationFacingDot) continue;
                            Point pos = group[i].Position;
                            float depth = Point.Dot(pos, forward);
                            depths.Add(depth);
                            formed.Add((group[i].Id, depth, Point.Dot(pos, lateral)));
                        }
                        if (formed.Count < 2) continue;
                        depths.Sort();
                        float median = depths[depths.Count / 2];
                        formed.RemoveAll(e => Math.Abs(e.depth - median) > FormationDepthTol);
                        formed.Sort((a, b) => a.side != b.side ? a.side.CompareTo(b.side) : a.id.CompareTo(b.id));
                        for (int start = 0; start < formed.Count;)
                        {
                            int end = start + 1;
                            int key = formed[start].id;
                            float minDepth = formed[start].depth, maxDepth = minDepth;
                            while (end < formed.Count && formed[end].side - formed[end - 1].side <= LineHoleGap)
                            {
                                key = Math.Min(key, formed[end].id);
                                minDepth = Math.Min(minDepth, formed[end].depth);
                                maxDepth = Math.Max(maxDepth, formed[end].depth);
                                end++;
                            }
                            int size = end - start;
                            float span = formed[end - 1].side - formed[start].side;
                            // A file facing forward is not a shoulder-to-shoulder line.
                            if (size > 1 && span > 0.01f && span >= maxDepth - minDepth)
                            {
                                for (int i = start; i < end; i++) EffectiveOf[formed[i].id] = key;
                                EffectiveSize[key] = size;
                                EffectiveForward[key] = forward;
                                formedCount += size;
                                if (size > biggest) { biggest = size; biggestKey = key; }
                            }
                            start = end;
                        }
                    }
                    int groupKey = group[0].Id;
                    if (biggest > formedCount - biggest)
                    {
                        SuperGroups.Add(groupKey);
                        SuperEffectiveKey[groupKey] = biggestKey;
                    }
                    if (biggest == group.Count) CompleteGroups.Add(groupKey);
                }
            }

            // Position-only callers can infer a heading from nearby enemies, never the frozen frame.
            private static Point TowardNearbyEnemies(List<Body> group, List<Body> ordered, Func<int, int, bool> hostile)
            {
                Point centre = Centre(group), offset = new Point();
                float nearest = float.MaxValue;
                foreach (Body enemy in ordered)
                    if (hostile(group[0].Team, enemy.Team))
                        nearest = Math.Min(nearest, (enemy.Position - centre).Length);
                foreach (Body enemy in ordered)
                    if (hostile(group[0].Team, enemy.Team) && (enemy.Position - centre).Length <= nearest + 8f)
                        offset += enemy.Position - centre;
                return offset.Length > 0.01f ? offset.Unit : default;
            }

            private void ClearFormations()
            {
                EffectiveOf.Clear(); EffectiveSize.Clear(); EffectiveForward.Clear();
                SuperGroups.Clear(); SuperEffectiveKey.Clear(); CompleteGroups.Clear();
            }

            public void Clear()
            {
                _axes.Clear(); _contacts.Clear(); _rejoining.Clear();
                _preferred.Clear(); _changedAt.Clear(); Frames.Clear();
                ClearFormations();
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
                                && (b.Position - group[i].Position).Length <= GroupChainRange)
                            { visited.Add(b.Id); group.Add(b); }
                    group.Sort((a, b) => a.Id.CompareTo(b.Id));
                    groups.Add(group);
                }
                DetectFormations(groups, ordered, hostile);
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
                            forward, depth, side, nearest, contact, returning, recovery, own[0].Id,
                            EffectiveOf.ContainsKey(self.Id));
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
