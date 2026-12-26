using System;
using System.Collections.Generic;
using Frame = CombatAI.ManagedGroupTactics.Frame;
using Frontline = CombatAI.ManagedGroupTactics.Frontline;
using Point = CombatAI.ManagedGroupTactics.Point;

namespace CombatAI
{
    // Group intent precedes individual commitments. Both runtimes supply the same
    // kind of snapshot; neither the attack FSM nor the locomotion channel lives here.
    internal sealed class ManagedGroupCoordination
    {
        private const float AssembleSeconds = 2f;
        private const float JoinRange = 10f;
        private const float Spacing = 1.25f;

        internal readonly struct Unit
        {
            public readonly int Id, Team, Target;
            public readonly Point Position;
            public readonly float Reach;
            public readonly bool Controlled, Shaken;

            // Shaken: just baited by a held attack or struck through the guard.
            public Unit(int id, int team, Point position, float reach, int target = -1, bool controlled = true,
                bool shaken = false)
            { Id = id; Team = team; Position = position; Reach = reach; Target = target; Controlled = controlled; Shaken = shaken; }
        }

        internal enum Phase { Assemble, Advance, Rejoin, Contact }

        internal readonly struct Order
        {
            public readonly int Opponent;
            public readonly Point Forward, Goal, Repair, RepairForward, Secondary, ReliefGoal;
            public readonly int ReliefTarget;
            public readonly Frame LocalFrame;
            public readonly Phase Stage;
            public readonly float Pace;
            public readonly bool HasRepair, UnderPressure, HasSecondary;
            public readonly ManagedBattleLine.Station Station;

            public Order(int opponent, Point forward, Point goal, Phase stage, float pace,
                Frame localFrame, Point repair, bool hasRepair, bool underPressure, Point secondary, bool hasSecondary,
                int reliefTarget = -1, Point reliefGoal = default, Point repairForward = default,
                ManagedBattleLine.Station station = default)
            {
                Station = station;
                Opponent = opponent; Forward = forward; Goal = goal; Stage = stage; Pace = pace;
                LocalFrame = localFrame; Repair = repair; HasRepair = hasRepair; UnderPressure = underPressure;
                Secondary = secondary; HasSecondary = hasSecondary;
                ReliefTarget = reliefTarget; ReliefGoal = reliefGoal;
                RepairForward = repairForward;
            }

            public Order At(ManagedBattleLine.Station station)
                => new Order(Opponent, Forward, station.Slot, Stage, Pace, LocalFrame, Repair, HasRepair, UnderPressure,
                    Secondary, HasSecondary, ReliefTarget, ReliefGoal, RepairForward, station);

            public Point FightGoal(Point position, Point target, float reach, bool needsSpace, bool settlingRepair = false)
            {
                Point goal = settlingRepair && !needsSpace && (target - position).Length <= reach
                    ? position : LocalFrame.FightGoal(position, target, reach, needsSpace);
                if ((target - position).Length > reach) return goal;
                if (HasSecondary && UnderPressure)
                {
                    Point primary = target - position, other = Secondary - position;
                    if (primary.Length > 0.01f && other.Length > 0.01f)
                    {
                        float spread = Point.Dot(primary.Unit, other.Unit);
                        Point lateral = new Point(-primary.Unit.Y, primary.Unit.X);
                        for (int sign = -1; sign <= 1; sign += 2)
                        {
                            Point side = position + lateral * (sign * 0.45f);
                            if ((target - side).Length <= reach && (Secondary - side).Length > other.Length
                                && Point.Dot((target - side).Unit, (Secondary - side).Unit) > spread + 0.08f)
                                return side;
                        }
                    }
                }
                return UnderPressure && !needsSpace ? position : goal;
            }

            public bool SafeRepairStep(Point position, Point target, float reach, Point facing, Point goal)
            {
                if (!HasRepair || RepairForward.Length < 0.01f || facing.Length < 0.01f) return false;
                Point enemy = target - goal;
                float distance = enemy.Length;
                return distance >= Math.Min((target - position).Length, 0.85f) && distance <= reach
                    && Point.Dot(enemy.Unit, facing) >= 0.55f && Point.Dot(enemy.Unit, RepairForward) >= 0.55f
                    && (Repair - goal).Length + 0.01f < (Repair - position).Length
                    && (!HasSecondary || (Secondary - goal).Length + 0.12f >= (Secondary - position).Length);
            }

            public Point RepairStep(Point position, Point target, float reach, Point facing)
            {
                Point offset = Repair - position;
                float gap = offset.Length;
                if (!HasRepair || gap <= 0.35f || Point.Dot((target - position).Unit, facing) < 0.55f
                    || Point.Dot((target - position).Unit, RepairForward) < 0.55f) return default;
                Point forward = offset / gap;
                Point across = new Point(-forward.Y, forward.X);
                Point best = default;
                float bestGap = gap;
                for (int length = 0; length < 2; length++)
                    for (int side = -1; side <= 1; side++)
                    {
                        Point dir = side == 0 ? forward : forward * 0.866f + across * (side * 0.5f);
                        Point step = dir * Math.Min(gap, length == 0 ? 0.38f : 0.22f);
                        Point goal = position + step;
                        float left = (Repair - goal).Length;
                        if (left >= bestGap || !SafeRepairStep(position, target, reach, facing, goal)) continue;
                        best = step;
                        bestGap = left;
                    }
                return best;
            }
        }

        internal enum ExchangeMove { None, Press, GiveGround, Outside, Repair }

        internal struct ExchangeFootwork
        {
            private int _target;
            private Point _goal, _direction;
            private float _end, _next, _repairSettleUntil;
            private ExchangeMove _step;

            public bool IsSettlingRepair(int targetId, float now)
                => targetId == _target && now < _repairSettleUntil && now + 1.5f >= _repairSettleUntil;

            public bool TryGoal(Order order, float now, int targetId, Point position, Point target, float reach,
                bool free, bool opening, bool readyThreat, bool flankOpening, out Point goal, out ExchangeMove move,
                Point repairFacing = default)
            {
                goal = position;
                move = ExchangeMove.None;
                if (targetId != _target || now + 1.5f < _next) this = default;
                _target = targetId;
                Point offset = target - position;
                float distance = offset.Length;
                Frame line = order.LocalFrame;
                if (!free || order.Stage != Phase.Contact || (!line.HasAllies && !order.HasRepair)
                    || distance > reach || distance < 0.01f)
                {
                    _step = ExchangeMove.None;
                    return false;
                }

                Point aim = offset / distance;
                if (_step != ExchangeMove.None)
                {
                    Point remaining = _goal - position;
                    if (now < _end && remaining.Length > 0.12f && Point.Dot(remaining, _direction) > 0f
                        && (!readyThreat || _step == ExchangeMove.GiveGround)
                        && (_step == ExchangeMove.Repair
                            ? order.SafeRepairStep(position, target, reach, repairFacing, _goal)
                            : line.HasAllies && SafeStep(order, position, target, _goal, reach)))
                    {
                        goal = _goal;
                        move = _step;
                        return true;
                    }
                    _step = ExchangeMove.None;
                }
                if (now < _next) return false;

                Point step = readyThreat ? default : order.RepairStep(position, target, reach, repairFacing);
                if (step.Length > 0.16f) move = ExchangeMove.Repair;
                else if (!line.HasAllies) return false;
                else if (readyThreat)
                {
                    if (distance > reach * 0.9f || Point.Dot(aim, line.Forward) < 0.35f) return false;
                    step = aim * -Math.Min(0.32f, reach * 0.97f - distance);
                    move = ExchangeMove.GiveGround;
                }
                else if (opening && Point.Dot(aim, line.Forward) >= 0.5f)
                {
                    int outside = line.Left < 0 && line.Right >= 0 ? -1 : line.Right < 0 && line.Left >= 0 ? 1 : 0;
                    if (flankOpening && outside != 0 && !order.UnderPressure
                        && outside * (Point.Dot(position, line.Lateral) - line.Side) < 0.25f)
                    {
                        step = line.Lateral * (outside * 0.32f) + aim * 0.16f;
                        move = ExchangeMove.Outside;
                    }
                    else
                    {
                        if (distance < reach * 0.96f) return false;
                        step = aim * Math.Min(0.4f, distance - reach * 0.82f);
                        move = ExchangeMove.Press;
                    }
                }
                else return false;

                Point next = position + step;
                if (step.Length < 0.16f || (move != ExchangeMove.Repair && !SafeStep(order, position, target, next, reach)))
                { move = ExchangeMove.None; return false; }
                _goal = goal = next;
                _direction = step.Unit;
                _step = move;
                _end = now + 0.42f;
                _next = now + 0.9f;
                if (move == ExchangeMove.Repair) _repairSettleUntil = now + 0.7f;
                return true;
            }

            private static bool SafeStep(Order order, Point position, Point target, Point goal, float reach)
            {
                Frame line = order.LocalFrame;
                float nowDepth = Point.Dot(position, line.Forward) - line.Depth;
                float nextDepth = Point.Dot(goal, line.Forward) - line.Depth;
                return (target - goal).Length <= reach && nextDepth <= Math.Max(nowDepth, 0.60f)
                    && nextDepth >= Math.Min(nowDepth, -0.65f)
                    && (!order.HasSecondary || (order.Secondary - goal).Length + 0.22f >= (order.Secondary - position).Length);
            }
        }

        internal struct LineRelief
        {
            private int _target;
            private float _until, _waitUntil, _retryAt;
            private Point _goal, _direction;
            private bool _active;

            public bool TryGoal(Order order, float now, int targetId, Point position, Point target, float reach, out Point goal)
            {
                goal = position;
                if (_target != targetId || now + 3f < _retryAt) this = default;
                _target = targetId;
                Point enemy = target - position;
                if (_active)
                {
                    Point step = _goal - position;
                    if (now < _until && step.Length > 0.18f && Point.Dot(step, _direction) > 0f
                        && enemy.Length <= ManagedGroupTactics.LocalMatchupRange(reach) && Point.Dot(enemy, _direction) <= 0.2f
                        && ClearsThreat(order, position, _goal))
                    {
                        goal = _goal;
                        return true;
                    }
                    _active = false;
                    // Give an opponent already coming with us a moment to
                    // step into range rather than instantly lunging back.
                    if (step.Length <= 0.22f && enemy.Length > reach && enemy.Length <= reach + 0.9f)
                        _waitUntil = now + 0.45f;
                }
                if (now < _waitUntil && enemy.Length > reach && enemy.Length <= reach + 0.9f
                    && ClearsThreat(order, position, position + _direction * 0.18f))
                    return true;
                _waitUntil = 0f;
                Point withdrawal = order.ReliefGoal - position;
                if (now < _retryAt || order.ReliefTarget != targetId || enemy.Length > reach + 0.1f
                    || withdrawal.Length < 0.35f || Point.Dot(enemy, withdrawal) > 0f
                    || !ClearsThreat(order, position, order.ReliefGoal)) return false;
                _goal = goal = order.ReliefGoal;
                _direction = withdrawal.Unit;
                _until = now + 1.1f;
                _retryAt = now + 2.8f;
                _active = true;
                return true;
            }

            private static bool ClearsThreat(Order order, Point position, Point goal)
                => !order.HasSecondary || (order.Secondary - goal).Length + 0.08f >= (order.Secondary - position).Length;
        }

        internal struct Footwork
        {
            private int _target;
            private float _until, _retryAt;
            private Point _goal, _direction;
            private bool _active, _underPressure, _wasPressured;

            public Point Goal(Order order, float now, int targetId, Point position, Point target, float reach, bool needsSpace,
                bool settlingRepair = false)
            {
                Point proposed = order.FightGoal(position, target, reach, needsSpace, settlingRepair);
                float distance = (target - position).Length;
                if (_target != targetId || now + 1f < _until || distance > reach || needsSpace)
                {
                    this = default;
                    _target = targetId;
                    if (distance > reach || needsSpace) return proposed;
                }

                if (order.UnderPressure && !_wasPressured) _retryAt = now;
                _wasPressured = order.UnderPressure;
                if (_active)
                {
                    Point remaining = _goal - position;
                    if (now < _until && remaining.Length > 0.18f && Point.Dot(remaining, _direction) > 0f
                        && (target - _goal).Length <= reach
                        && (!order.UnderPressure || (_underPressure && (!order.HasSecondary
                            || (order.Secondary - _goal).Length >= (order.Secondary - position).Length))))
                        return _goal;
                    _active = false;
                    // Don't follow a finished or blocked correction with its opposite.
                    _retryAt = now + (order.UnderPressure && !_underPressure ? 0f : 0.28f);
                }

                Point step = proposed - position;
                float length = step.Length;
                if (now < _retryAt || length <= 0.18f) return position;
                _direction = step.Unit;
                _goal = position + _direction * Math.Min(length, 0.5f);
                // Keep a little range in reserve so an alignment step doesn't
                // immediately turn into another chase as the enemy shifts.
                if ((target - _goal).Length > Math.Max(distance, reach - 0.1f)) return position;
                _active = true;
                _underPressure = order.UnderPressure;
                _until = now + 0.45f;
                return _goal;
            }
        }

        private sealed class Group
        {
            public readonly List<Unit> Members = new List<Unit>();
            public int Key => Members[0].Id;
            public int Team => Members[0].Team;
            public Point Centre;
            public Group Proposal, Opponent;
        }

        private sealed class Memory
        {
            public int[] Home = Array.Empty<int>(), Fragment = Array.Empty<int>();
            public int Opponent = -1, Secondary = -1;
            public float Since;
        }

        private readonly Dictionary<int, Memory> _memory = new Dictionary<int, Memory>();
        private readonly Dictionary<int, Group> _byMember = new Dictionary<int, Group>();
        private readonly Dictionary<int, Order> _orders = new Dictionary<int, Order>();
        private readonly List<(Unit attacker, Unit target)> _exchanges = new List<(Unit, Unit)>();
        private readonly ManagedBattleLine _line = new ManagedBattleLine();

        private readonly Dictionary<int, Unit> _units = new Dictionary<int, Unit>();
        private const float Body = 0.75f;

        // How well a target suits the actor's place in the line (see ManagedBattleLine.Fit).
        // A route that runs between a fighting pair is never a fit.
        public int LineFit(int actor, int target)
        {
            if (_units.TryGetValue(actor, out Unit self) && _units.TryGetValue(target, out Unit enemy))
            {
                Point route = enemy.Position - self.Position;
                float length = route.Length;
                if (length > self.Reach + 0.4f
                    && CrossesFight(actor, self.Position, route * ((length - self.Reach) / length))) return -1;
            }
            return _line.Fit(actor, target);
        }

        public bool TryGetOrder(int id, out Order order) => _orders.TryGetValue(id, out order);

        internal bool CanCross(int id, Point position, Point step) => !CrossesFight(id, position, step);

        public void Clear()
        {
            _memory.Clear(); _byMember.Clear(); _orders.Clear(); _exchanges.Clear(); _line.Clear(); _units.Clear();
        }

        public static float ContactRange(float reach) => Math.Max(4.5f, 2.75f * reach);

        // Steps go around bodies and fighting pairs, or wait: nobody shoves a way
        // through to reach a place or a target. `bodies` are live positions of the
        // other agents nearby.
        public Point KeepClearOfFights(int id, Point position, Point direction, float probe, Func<Point, bool> terrainAllows,
            IReadOnlyList<Point> bodies = null)
        {
            bool Blocked(Point dir) => (probe >= 0.15f && CrossesFight(id, position, dir * probe))
                || Shoves(position, dir, probe, bodies);
            if (!Blocked(direction)) return direction;
            // Try forward-slanting alternatives before holding at the edge.
            Point lateral = new Point(-direction.Y, direction.X);
            for (int i = 0; i < 3; i++)
            {
                float along = i == 0 ? 0.71f : i == 1 ? 0.29f : -0.17f, across = i == 0 ? 0.71f : i == 1 ? 0.96f : 0.98f;
                for (int side = -1; side <= 1; side += 2)
                {
                    Point alt = (direction * along + lateral * (across * side)).Unit;
                    if (!Blocked(alt) && terrainAllows(alt)) return alt;
                }
            }
            return default;
        }

        private static bool Shoves(Point position, Point direction, float probe, IReadOnlyList<Point> bodies)
        {
            if (bodies == null) return false;
            float look = Clamp(probe, 0.35f, 0.7f);
            for (int i = 0; i < bodies.Count; i++)
            {
                Point offset = bodies[i] - position;
                float distance = offset.Length, along = Point.Dot(offset, direction);
                if (distance > look + Body || along <= 0f) continue;
                if ((offset - direction * Math.Min(along, look)).Length < Math.Min(Body, distance) - 0.02f) return true;
            }
            return false;
        }

        private bool CrossesFight(int id, Point position, Point step)
        {
            foreach (var exchange in _exchanges)
            {
                if (id == exchange.attacker.Id || id == exchange.target.Id) continue;
                Point axis = exchange.target.Position - exchange.attacker.Position;
                float length = axis.Length;
                Point offset = position - exchange.attacker.Position;
                if (offset.Length > length + step.Length + 0.4f) continue;
                axis /= length;
                Point across = new Point(-axis.Y, axis.X);
                float x = Point.Dot(offset, axis), dx = Point.Dot(step, axis);
                float y = Point.Dot(offset, across), dy = Point.Dot(step, across);
                const float edge = 0.2f, halfWidth = 0.32f;
                float near = 0f, far = 1f;
                if (x > edge && x < length - edge && Math.Abs(y) < halfWidth)
                {
                    // A fighter already between the pair must be allowed to get out.
                    if (Math.Abs(y + dy) > Math.Abs(y) + 0.1f || x + dx <= edge || x + dx >= length - edge) continue;
                    return true;
                }
                if (ClipInterval(x, dx, edge, length - edge, ref near, ref far)
                    && ClipInterval(y, dy, -halfWidth, halfWidth, ref near, ref far)) return true;
            }
            return false;
        }

        private static bool ClipInterval(float from, float delta, float min, float max, ref float near, ref float far)
        {
            if (Math.Abs(delta) < 0.001f) return from > min && from < max;
            float a = (min - from) / delta, b = (max - from) / delta;
            near = Math.Max(near, Math.Min(a, b));
            far = Math.Min(far, Math.Max(a, b));
            return far > near;
        }

        public bool AllowsTarget(int actor, int target, float distance, float reach, bool incumbent, bool recentHit)
        {
            if (incumbent || recentHit || !_orders.TryGetValue(actor, out Order order)) return true;
            if (distance <= ManagedGroupTactics.LocalMatchupRange(reach)) return true;
            if (distance > ContactRange(reach)) return false;
            return _byMember.TryGetValue(target, out Group group) && group.Key == order.Opponent;
        }

        public void Update(IList<Unit> units, Frontline frontline, float now, Func<int, int, bool> hostile = null)
        {
            hostile ??= (a, b) => a != b;
            _orders.Clear();
            _byMember.Clear();
            _exchanges.Clear();
            Dictionary<int, Unit> byId = _units;
            byId.Clear();
            foreach (Unit u in units) byId[u.Id] = u;
            foreach (Unit u in units)
                if (byId.TryGetValue(u.Target, out Unit target) && hostile(u.Team, target.Team)
                    && (target.Target != u.Id || u.Id < target.Id))
                {
                    float distance = (u.Position - target.Position).Length;
                    if (distance > 0.55f && distance <= (target.Target == u.Id ? Math.Max(u.Reach, target.Reach) : u.Reach) + 0.3f)
                        _exchanges.Add((u, target));
                }
            var groups = new List<Group>();
            var ordered = new List<Unit>(units);
            ordered.Sort((a, b) => a.Id.CompareTo(b.Id));
            var byCore = new Dictionary<int, Group>();
            var fragments = new Dictionary<int, List<Unit>>();
            foreach (Unit u in ordered)
            {
                if (!frontline.Frames.TryGetValue(u.Id, out Frame frame)) continue;
                if (!byCore.TryGetValue(frame.Core, out Group group))
                {
                    byCore[frame.Core] = group = new Group();
                    groups.Add(group);
                }
                group.Members.Add(u);
                _byMember[u.Id] = group;
                if (!frontline.EffectiveOf.TryGetValue(u.Id, out int fragment)) continue;
                if (!fragments.TryGetValue(fragment, out List<Unit> formed))
                    fragments[fragment] = formed = new List<Unit>();
                formed.Add(u);
            }
            // Non-managed enemies still need to be recognized as a body of troops.
            foreach (Unit seed in ordered)
            {
                if (_byMember.ContainsKey(seed.Id)) continue;
                var group = new Group();
                group.Members.Add(seed);
                _byMember[seed.Id] = group;
                for (int i = 0; i < group.Members.Count; i++)
                    foreach (Unit u in ordered)
                        if (u.Team == seed.Team && !_byMember.ContainsKey(u.Id)
                            && (u.Position - group.Members[i].Position).Length <= ManagedGroupTactics.GroupChainRange)
                        { group.Members.Add(u); _byMember[u.Id] = group; }
                groups.Add(group);
            }
            foreach (Group group in groups)
            {
                group.Centre = Centre(group.Members);
                foreach (Unit u in group.Members)
                    if (u.Controlled && !_memory.ContainsKey(u.Id))
                        _memory[u.Id] = new Memory { Since = now };
            }
            foreach (Group group in groups)
                group.Proposal = ChooseOpponent(group, groups, hostile, respond: false);
            foreach (Group group in groups)
                group.Opponent = ChooseOpponent(group, groups, hostile, respond: true);

            _line.Update(units, groups.ConvertAll(g => g.Members), now, hostile, frontline.EffectiveOf.ContainsKey);
            var fragmentIds = new Dictionary<int, int[]>();
            foreach (var entry in fragments)
                fragmentIds[entry.Key] = entry.Value.ConvertAll(u => u.Id).ToArray();
            foreach (Group group in groups)
            {
                Group foe = group.Opponent;
                if (foe == null) continue;
                Point heading = foe.Centre - group.Centre;
                Point forward = heading.Length > 0.01f ? heading.Unit : default;
                Point lateral = new Point(-forward.Y, forward.X);
                var ranks = new List<Unit>(group.Members);
                ranks.Sort((a, b) => CompareAcross(a, b, lateral));
                var depths = ranks.ConvertAll(u => Point.Dot(u.Position - group.Centre, forward));
                depths.Sort();
                float depth = depths[depths.Count / 2];
                int[] home = group.Members.ConvertAll(u => u.Id).ToArray();
                Group join = FindJoinGroup(group, groups);
                float spacing = Math.Max(0.9f, Math.Min(Spacing, 20f / Math.Max(1, ranks.Count - 1)));
                int leading = -1, leadSize = 0;
                foreach (Unit ally in group.Members)
                    if (frontline.EffectiveOf.TryGetValue(ally.Id, out int fragment)
                        && fragments[fragment].Count > leadSize)
                    { leading = fragment; leadSize = fragments[fragment].Count; }

                for (int i = 0; i < ranks.Count; i++)
                {
                    Unit u = ranks[i];
                    if (!u.Controlled) continue;
                    Memory memory = _memory[u.Id];
                    memory.Opponent = foe.Key;
                    if (home.Length >= LiveCount(memory.Home)) memory.Home = home;

                    float nearest = float.MaxValue;
                    float secondaryRange = ManagedGroupTactics.LocalMatchupRange(u.Reach);
                    Point secondary = default;
                    bool hasSecondary = false;
                    int secondaryId = -1;
                    float previousRange = float.MaxValue;
                    Point previousSecondary = default;
                    bool hasOpponent = false;
                    Point opponent = default;
                    int threats = 0;
                    foreach (Unit enemy in ordered)
                    {
                        if (!hostile(u.Team, enemy.Team)) continue;
                        float distance = (enemy.Position - u.Position).Length;
                        if (enemy.Id == u.Target) { hasOpponent = true; opponent = enemy.Position; }
                        nearest = Math.Min(nearest, distance);
                        if (distance <= ManagedGroupTactics.LocalMatchupRange(u.Reach)
                            && (enemy.Target == u.Id || distance <= u.Reach * 1.35f)) threats++;
                        if (enemy.Id != u.Target && distance < ManagedGroupTactics.LocalMatchupRange(u.Reach)
                            && (enemy.Target == u.Id || distance <= u.Reach * 1.5f || _line.Closing(enemy.Id, u.Position)))
                        {
                            if (enemy.Id == memory.Secondary)
                            { previousRange = distance; previousSecondary = enemy.Position; }
                            if (distance < secondaryRange)
                            { secondaryRange = distance; secondary = enemy.Position; secondaryId = enemy.Id; }
                        }
                    }
                    if (previousRange <= secondaryRange + 0.45f)
                    { secondary = previousSecondary; secondaryId = memory.Secondary; }
                    hasSecondary = secondaryId >= 0;
                    memory.Secondary = secondaryId;
                    bool contact = nearest <= ContactRange(u.Reach);
                    bool formed = frontline.EffectiveOf.TryGetValue(u.Id, out int key);
                    Frame local = formed ? LocalFrame(u, fragments[key], group.Members, frontline.EffectiveForward[key]) : default;
                    Point repair = default, repairForward = default;
                    bool hasRepair = false;
                    Point relief = default;
                    int reliefTarget = -1;
                    if (leading >= 0 && (!formed || key != leading))
                    {
                        Point lineForward = frontline.EffectiveForward[leading];
                        repairForward = lineForward;
                        List<Unit> core = fragments[leading];
                        hasRepair = formed
                            ? TryLinkFragment(u, fragments[key], core, local.Forward, lineForward, out repair)
                            : TryRepair(u, memory, core, lineForward, out repair);
                        if (!formed && hasOpponent && (opponent - u.Position).Length <= u.Reach + 0.1f
                            && TryLineRelief(u, core, lineForward, opponent, ordered, hostile, out relief))
                            reliefTarget = u.Target;
                    }
                    if (formed && fragmentIds[key].Length >= LiveCount(memory.Fragment))
                        memory.Fragment = fragmentIds[key];

                    Point toward = forward;
                    Point goal = u.Position;
                    Phase phase = Phase.Contact;
                    float pace = 0.75f;
                    if (!contact)
                    {
                        if (join != null)
                        {
                            phase = Phase.Rejoin;
                            Point joinFront = join.Opponent != null ? join.Opponent.Centre - join.Centre : heading;
                            toward = joinFront.Length > 0.01f ? joinFront.Unit : forward;
                            goal = JoinEdge(u, join, toward);
                        }
                        else
                        {
                            float side = Point.Dot(u.Position - group.Centre, lateral);
                            float sideError = (i - (ranks.Count - 1) * 0.5f) * spacing - side;
                            float depthError = depth - Point.Dot(u.Position - group.Centre, forward);
                            bool needsShape = depths[depths.Count - 1] - depths[0] > 1f
                                || !frontline.CompleteGroups.Contains(group.Key)
                                || (formed && Point.Dot(local.Forward, forward) < 0.5f);
                            bool assemble = ranks.Count > 1 && needsShape && now - memory.Since < AssembleSeconds;
                            phase = assemble ? Phase.Assemble : Phase.Advance;
                            float step = assemble ? Clamp(depthError, -0.7f, 0.9f) : 2f + Clamp(depthError, -0.95f, 0.3f);
                            goal += forward * step + lateral * Clamp(sideError, -1.05f, 1.05f);
                            pace = assemble ? 0.55f : depthError < -0.6f ? 0.68f : 1f;
                        }
                    }
                    else if (u.Target < 0 && nearest > ManagedGroupTactics.LocalMatchupRange(u.Reach))
                    {
                        // Close the last gap if no path-valid matchup has been published yet.
                        goal += toward * 0.8f;
                    }
                    var order = new Order(foe.Key, toward, goal, phase, pace, local, repair, hasRepair, threats >= 2,
                        secondary, hasSecondary, reliefTarget, relief, repairForward);
                    _orders[u.Id] = _line.TryGet(u.Id, out ManagedBattleLine.Station station) ? order.At(station) : order;
                }
            }
            var expired = new List<int>();
            foreach (int id in _memory.Keys)
                if (!_byMember.ContainsKey(id)) expired.Add(id);
            foreach (int id in expired) _memory.Remove(id);
        }

        private Group ChooseOpponent(Group group, List<Group> groups, Func<int, int, bool> hostile, bool respond)
        {
            Group best = null, previous = null;
            foreach (Unit u in group.Members)
                if (_memory.TryGetValue(u.Id, out Memory memory) && _byMember.TryGetValue(memory.Opponent, out previous)) break;
            float score = float.MaxValue;
            foreach (Group other in groups)
            {
                if (!hostile(group.Team, other.Team)) continue;
                float distance = (other.Centre - group.Centre).Length;
                float cost = distance - Math.Min(5f, (other.Members.Count - 1) * 1.25f);
                if (other == previous) cost -= 2f;
                if (respond && other.Proposal == group) cost -= 3f;
                if (best == null || cost < score || (cost == score && other.Key < best.Key)) { best = other; score = cost; }
            }
            return best;
        }

        private Group FindJoinGroup(Group group, List<Group> groups)
        {
            Group best = null;
            float cost = JoinRange;
            foreach (Group other in groups)
            {
                if (other.Team != group.Team || other.Members.Count <= group.Members.Count) continue;
                float distance = float.MaxValue;
                bool former = false, formerFragment = false;
                foreach (Unit ally in other.Members)
                {
                    distance = Math.Min(distance, (ally.Position - group.Centre).Length);
                    foreach (Unit u in group.Members)
                        if (_memory.TryGetValue(u.Id, out Memory m))
                        {
                            former |= Array.IndexOf(m.Home, ally.Id) >= 0;
                            formerFragment |= Array.IndexOf(m.Fragment, ally.Id) >= 0;
                        }
                }
                if (distance > JoinRange || (!former && (group.Members.Count > 2 || distance > 6f))) continue;
                float c = distance - (formerFragment ? 4f : former ? 3f : 0f);
                if (c < cost) { cost = c; best = other; }
            }
            return best;
        }

        private int LiveCount(int[] ids)
        {
            int count = 0;
            foreach (int id in ids) if (_byMember.ContainsKey(id)) count++;
            return count;
        }

        private static Point JoinEdge(Unit u, Group group, Point forward)
        {
            Point lateral = new Point(-forward.Y, forward.X);
            float min = float.MaxValue, max = float.MinValue;
            foreach (Unit ally in group.Members)
            {
                float s = Point.Dot(ally.Position - group.Centre, lateral);
                min = Math.Min(min, s); max = Math.Max(max, s);
            }
            float side = Point.Dot(u.Position - group.Centre, lateral);
            return group.Centre + lateral * (side < (min + max) * 0.5f ? min - Spacing : max + Spacing) - forward * 0.25f;
        }

        private static bool TryRepair(Unit u, Memory memory, List<Unit> core, Point forward, out Point repair)
        {
            Point lateral = new Point(-forward.Y, forward.X);
            float best = float.MaxValue;
            repair = default;
            foreach (Unit ally in core)
            {
                Point offset = u.Position - ally.Position;
                if (offset.Length > 4f) continue;
                Point slot = ally.Position + lateral * (Point.Dot(offset, lateral) < 0f ? -Spacing : Spacing);
                if (core.Exists(x => (x.Position - slot).Length < 0.7f)) continue;
                float cost = (slot - u.Position).Length - (Array.IndexOf(memory.Fragment, ally.Id) >= 0 ? 0.65f : 0f);
                if (cost < best) { best = cost; repair = slot; }
            }
            return best < float.MaxValue;
        }

        private static bool TryLineRelief(Unit u, List<Unit> core, Point forward, Point opponent,
            List<Unit> units, Func<int, int, bool> hostile, out Point goal)
        {
            goal = default;
            Point lateral = new Point(-forward.Y, forward.X);
            Point left = default, right = default;
            float leftGap = 2.3f, rightGap = 2.3f;
            foreach (Unit ally in core)
            {
                Point offset = ally.Position - u.Position;
                float side = Point.Dot(offset, lateral);
                if (side < -0.45f && -side < leftGap) { leftGap = -side; left = offset; }
                if (side > 0.45f && side < rightGap) { rightGap = side; right = offset; }
            }
            if (left.Length <= 0.01f || right.Length <= 0.01f) return false;
            float depth = -Point.Dot(left * rightGap + right * leftGap, forward) / (leftGap + rightGap);
            if (depth < 0.95f || depth > 2.8f || Point.Dot(opponent - u.Position, forward) < 0.15f) return false;

            // Give ground into the gap rather than strafe across either ally.
            Point retreat = forward * -Math.Min(1.15f, depth - 0.28f);
            Point back = u.Position + retreat;
            float lengthSq = Point.Dot(retreat, retreat);
            foreach (Unit other in units)
            {
                Point offset = other.Position - u.Position;
                if (other.Id == u.Id || offset.Length > ManagedGroupTactics.LocalMatchupRange(u.Reach)) continue;
                if (hostile(u.Team, other.Team))
                {
                    if ((other.Position - back).Length + 0.12f < offset.Length) return false;
                }
                else if (other.Team == u.Team
                    && (offset - retreat * Clamp(Point.Dot(offset, retreat) / lengthSq, 0f, 1f)).Length < 0.63f)
                    return false;
            }
            goal = back;
            return true;
        }

        private static bool TryLinkFragment(Unit u, List<Unit> fragment, List<Unit> core, Point heading,
            Point lineForward, out Point repair)
        {
            repair = default;
            if (Point.Dot(heading, lineForward) < 0.7f) return false;
            Point lateral = new Point(-lineForward.Y, lineForward.X);
            float nearest = float.MaxValue;
            Point translation = default;
            foreach (Unit member in fragment)
                foreach (Unit ally in core)
                {
                    Point gap = ally.Position - member.Position;
                    float side = Point.Dot(gap, lateral);
                    float depth = Point.Dot(gap, lineForward);
                    float distance = gap.Length;
                    if (Math.Abs(side) <= ManagedGroupTactics.LineHoleGap || distance > 5f
                        || Math.Abs(depth) > ManagedGroupTactics.FormationDepthTol || distance >= nearest) continue;
                    nearest = distance;
                    translation = lateral * (side - Math.Sign(side) * Spacing) + lineForward * depth;
                }
            if (nearest == float.MaxValue) return false;
            repair = u.Position + translation;
            return true;
        }

        private static Frame LocalFrame(Unit u, List<Unit> allies, List<Unit> group, Point forward)
        {
            Point lateral = new Point(-forward.Y, forward.X);
            float side = Point.Dot(u.Position, lateral), left = float.MinValue, right = float.MaxValue;
            var depths = new List<float>(allies.Count);
            foreach (Unit ally in allies)
            {
                depths.Add(Point.Dot(ally.Position, forward));
                if (ally.Id == u.Id) continue;
                float s = Point.Dot(ally.Position, lateral);
                if (s < side) left = Math.Max(left, s);
                else right = Math.Min(right, s);
            }
            depths.Sort();
            float desired = left != float.MinValue && right != float.MaxValue ? (left + right) * 0.5f
                : left != float.MinValue ? left + Spacing : right != float.MaxValue ? right - Spacing : side;
            int leftId = -1, rightId = -1;
            foreach (Unit ally in group)
            {
                Point offset = ally.Position - u.Position;
                float across = Point.Dot(offset, lateral);
                if (offset.Length > 3f) continue;
                if (across < -0.35f) leftId = ally.Id;
                if (across > 0.35f) rightId = ally.Id;
            }
            return new Frame(allies[0].Id, allies.Count, leftId, rightId, forward,
                depths[depths.Count / 2], desired, 0f, true, false, default);
        }

        private static int CompareAcross(Unit a, Unit b, Point lateral)
        {
            int c = Point.Dot(a.Position - b.Position, lateral).CompareTo(0f);
            return c != 0 ? c : a.Id.CompareTo(b.Id);
        }

        private static Point Centre(List<Unit> members)
        {
            Point sum = default;
            foreach (Unit u in members) sum += u.Position;
            return sum / members.Count;
        }

        private static float Clamp(float v, float min, float max) => Math.Max(min, Math.Min(max, v));
    }
}
