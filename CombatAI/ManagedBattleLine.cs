using System;
using System.Collections.Generic;
using Point = CombatAI.ManagedGroupTactics.Point;
using Unit = CombatAI.ManagedGroupCoordination.Unit;

namespace CombatAI
{
    // The fighting line (research/39). Once a group meets the enemy its members
    // keep their left-to-right order in a shoulder-to-shoulder line, matched end
    // to end against the enemy front. Movement is leashed to that moving slot,
    // and the line shifts, gives ground and pushes together. The slot/facing
    // shape and the pressure fallback follow the Warband decode (research/37-38).
    // Engine-free: the mod and BattleBoard share it.
    internal sealed class ManagedBattleLine
    {
        // The line is planned during the approach, not once the sides have met.
        internal const float EnterRange = 12f, ExitRange = 14f;
        private const float FrontRange = 14f;
        private const float FrontDepth = 2.5f;
        private const float MinSpacing = 1.05f, MaxSpacing = 1.6f, CloseSpacing = 1.35f;
        private const float StandoffFactor = 0.86f;
        private const float PressureLimit = 10f;
        private const float GiveStep = 0.7f;
        private const float GiveBudget = 1.6f;
        private const float LoneRange = 2.6f;
        // Keeping up with the shoulders: neighbour range, the depth gap that
        // starts and ends a catch-up step, and how long a 2v1 overrides it.
        private const float KeepRange = 3f, KeepStart = 0.45f, KeepStop = 0.2f, LongDouble = 1.5f;

        internal enum Mode { None, Line, Push, Backing, Exposed, Regroup }

        internal readonly struct Station
        {
            public readonly Mode Mode;
            public readonly Point Slot, Forward, Threat;
            public readonly int Assigned;
            // Signed depth to the shoulders beside this fighter: ahead of him
            // (positive) or behind (negative). Zero when he has to fend for himself.
            public readonly float Keep;

            public Station(Mode mode, Point slot, Point forward, int assigned = -1, Point threat = default,
                float keep = 0f)
            { Mode = mode; Slot = slot; Forward = forward; Assigned = assigned; Threat = threat; Keep = keep; }

            public bool Active => Mode != Mode.None;
            public Point Lateral => new Point(-Forward.Y, Forward.X);

            // Where to stand to fight `target` without leaving the line.
            public Point FightPoint(Point position, Point target, float reach, float standoff)
            {
                if (Mode == Mode.Regroup || Mode == Mode.Exposed || Mode == Mode.Backing) return Slot;
                Point toTarget = target - Slot;
                Point want = target - (toTarget.Length > 0.01f ? toTarget.Unit : Forward) * standoff;
                Point offset = want - Slot;
                float side = Point.Dot(offset, Lateral), depth = Point.Dot(offset, Forward);
                float sideLeash = 0.8f, ahead = 1.1f;
                if (Mode == Mode.Push) { sideLeash = 2.2f; ahead = 2.5f; }
                else if (Math.Abs(Point.Dot(toTarget, Lateral)) > 1.5f * reach
                    || Point.Dot(toTarget, Forward) > 2f * reach || Point.Dot(toTarget, Forward) < -0.5f)
                {
                    // Targeting only hands out such a matchup when nothing is
                    // fightable from the line: step out for it, but never chase.
                    if ((target - position).Length > 2.5f * reach) return Slot;
                    sideLeash = ahead = 1.8f;
                }
                return Slot + Lateral * Clamp(side, -sideLeash, sideLeash) + Forward * Clamp(depth, -0.8f, ahead);
            }
        }

        // Per-agent execution: reaction lag, start/stop hysteresis, a breathing
        // standoff and a decaying heading drift. None of it changes the decision.
        internal struct Keeper
        {
            private bool _moving, _seeded, _keeping;
            private float _veer, _veerUntil, _lagUntil, _sway, _swayUntil;
            private Mode _mode;
            private uint _random;

            public Point Step(Station station, float now, int id, Point position, Point target, bool hasTarget,
                float reach, out float pace, out string phase, bool readying = false)
            {
                if (!_seeded) { _seeded = true; _random = Seed(id); }
                if (station.Mode != _mode)
                {
                    // Losing sight of the line or turning on a threat is answered
                    // after a beat, never on the same frame for every fighter.
                    if (_mode != Mode.None) _lagUntil = now + 0.08f + 0.18f * Next(ref _random);
                    _mode = station.Mode;
                }
                float standoff = ManagedGroupTactics.GroupStandoff(reach, station.Mode == Mode.Push);
                Point goal = hasTarget ? station.FightPoint(position, target, reach, standoff) : station.Slot;
                float gap = hasTarget ? (target - position).Length : float.MaxValue;
                _keeping = (station.Mode == Mode.Line || station.Mode == Mode.Push)
                    && gap <= reach * ManagedGroupTactics.GroupStartReach
                    && Math.Abs(station.Keep) > (_keeping ? KeepStop : KeepStart);
                if (_keeping)
                {
                    goal += station.Forward * (Point.Dot(position - goal, station.Forward)
                        + Clamp(station.Keep, -0.7f, 0.7f));
                    // Stay near fighting range of the own opponent, without crowding him.
                    Point from = goal - target;
                    goal = target + from.Unit * Clamp(from.Length, Math.Min(gap, reach * 0.85f),
                        Math.Max(gap, reach * 1.25f));
                }
                Point delta = goal - position;
                float distance = delta.Length;
                pace = 0f;
                phase = station.Mode == Mode.Backing ? "give-ground" : station.Mode == Mode.Exposed ? "turn-to-threat"
                    : station.Mode == Mode.Regroup ? "regroup" : station.Mode == Mode.Push ? "line-push" : "line-hold";
                if (station.Mode == Mode.Exposed) { _moving = false; return default; }
                bool outOfReach = gap > reach * 0.95f && hasTarget;
                if (now < _lagUntil || distance < (_moving || outOfReach || _keeping ? 0.1f : 0.28f))
                {
                    _moving = false;
                    if (!readying || !hasTarget || now < _lagUntil || station.Mode != Mode.Line && station.Mode != Mode.Push)
                        return default;
                    Point shift = ReadyStep(station, now, position, target, goal, reach, standoff);
                    if (shift.Length <= 0.1f) return default;
                    pace = 0.45f;
                    phase = "ready-step";
                    return shift;
                }
                _moving = true;
                if (station.Mode == Mode.Line) phase = "line-step";
                if (_keeping) phase = station.Keep > 0f ? "keep-up" : "ease-back";
                pace = station.Mode == Mode.Backing ? 0.75f
                    : station.Mode == Mode.Regroup ? (distance > 2f ? 1f : 0.7f)
                    : station.Mode == Mode.Exposed ? 0.85f
                    : distance > 2f ? 0.9f : Clamp(distance / 0.9f, 0.35f, station.Mode == Mode.Push ? 0.85f : 0.65f);
                if (now >= _veerUntil)
                {
                    _veer = _veer * 0.5f + (Next(ref _random) - 0.5f) * 0.55f;
                    _veerUntil = now + 0.25f + 0.35f * Next(ref _random);
                }
                Point direction = delta / distance;
                if (distance > 1.4f)
                {
                    float angle = _veer * Math.Min(1f, distance - 0.6f);
                    float c = (float)Math.Cos(angle), s = (float)Math.Sin(angle);
                    direction = new Point(direction.X * c - direction.Y * s, direction.X * s + direction.Y * c);
                }
                return direction * distance;
            }

            private Point ReadyStep(Station station, float now, Point position, Point target, Point goal,
                float reach, float standoff)
            {
                if ((target - position).Length > reach) return default;
                if (now >= _swayUntil)
                {
                    _sway = _sway > 0f ? -1f : 1f;
                    _swayUntil = now + 0.6f + 0.4f * Next(ref _random);
                }
                Point from = goal + station.Lateral * (_sway * 0.25f) - target;
                return target + from.Unit * Clamp(from.Length, standoff * 0.9f, reach * 0.97f) - position;
            }
        }

        private sealed class Memory
        {
            public Point Forward, Position, Velocity, BackingFrom;
            public float Pressure, BackingUntil, Given, SlotSide, Doubled;
            public bool Seen, HasSlot, LineOn, Shaken;
            public int Anchor = -1;
            public uint Random;
        }

        private readonly Dictionary<int, Memory> _memory = new Dictionary<int, Memory>();
        private readonly Dictionary<int, Unit> _units = new Dictionary<int, Unit>();
        private readonly Dictionary<int, Station> _stations = new Dictionary<int, Station>();
        private float _last = -1f;

        public void Clear() { _memory.Clear(); _units.Clear(); _stations.Clear(); _last = -1f; }

        public bool TryGet(int id, out Station station) => _stations.TryGetValue(id, out station);

        public bool Closing(int enemy, Point toward)
            => _memory.TryGetValue(enemy, out Memory m) && _units.TryGetValue(enemy, out Unit u)
                && Point.Dot(m.Velocity, (toward - u.Position).Unit) > 0.5f;

        // 2: the matched opponent; 1: fightable from the line; 0: no line yet;
        // -1: fighting it would mean leaving the line.
        public int Fit(int actor, int target)
        {
            if (!_stations.TryGetValue(actor, out Station station) || !station.Active
                || !_units.TryGetValue(actor, out Unit self) || !_units.TryGetValue(target, out Unit enemy)) return 0;
            float distance = (enemy.Position - self.Position).Length;
            if (station.Mode == Mode.Regroup) return distance <= 2f * self.Reach ? 0 : -1;
            if (target == station.Assigned) return 2;
            if (distance <= self.Reach) return 1;
            Point offset = enemy.Position - station.Slot;
            if (station.Mode == Mode.Push) return offset.Length <= self.Reach + 2.2f ? 1 : -1;
            float side = Math.Abs(Point.Dot(offset, station.Lateral)), depth = Point.Dot(offset, station.Forward);
            return side <= 1.3f && depth >= -0.6f && depth <= self.Reach + 1.2f ? 1 : -1;
        }

        public void Update(IList<Unit> units, IEnumerable<List<Unit>> groups, float now,
            Func<int, int, bool> hostile, Func<int, bool> formed)
        {
            float dt = _last < 0f ? 0f : Clamp(now - _last, 0f, 0.5f);
            _last = now;
            _units.Clear();
            _stations.Clear();
            foreach (Unit u in units)
            {
                _units[u.Id] = u;
                if (!_memory.TryGetValue(u.Id, out Memory m))
                    _memory[u.Id] = m = new Memory { Random = Seed(u.Id) };
                Point velocity = m.Seen && dt > 0.01f ? (u.Position - m.Position) / dt : default;
                m.Velocity = m.Velocity * 0.4f + velocity * 0.6f;
                m.Position = u.Position;
                m.Seen = true;
            }
            var gone = new List<int>();
            foreach (int id in _memory.Keys) if (!_units.ContainsKey(id)) gone.Add(id);
            foreach (int id in gone) _memory.Remove(id);

            var sorted = new List<Unit>(units);
            sorted.Sort((a, b) => a.Id.CompareTo(b.Id));
            foreach (List<Unit> group in groups)
                UpdateLine(group, sorted, now, dt, hostile, formed);
            foreach (Unit u in sorted)
                if (u.Controlled) UpdateRegroup(u, sorted, hostile);
        }

        private void UpdateLine(List<Unit> group, List<Unit> units, float now, float dt,
            Func<int, int, bool> hostile, Func<int, bool> formed)
        {
            bool wasOn = group.Exists(u => _memory[u.Id].LineOn);
            float nearest = float.MaxValue;
            var near = new List<Unit>();
            foreach (Unit e in units)
            {
                if (!hostile(group[0].Team, e.Team)) continue;
                float closest = float.MaxValue;
                foreach (Unit u in group) closest = Math.Min(closest, (e.Position - u.Position).Length);
                nearest = Math.Min(nearest, closest);
                if (closest <= FrontRange) near.Add(e);
            }
            bool on = near.Count > 0 && nearest <= (wasOn ? ExitRange : EnterRange);
            foreach (Unit u in group) _memory[u.Id].LineOn = on;
            if (!on) { foreach (Unit u in group) _memory[u.Id].HasSlot = false; return; }

            Point centre = default;
            foreach (Unit u in group) centre += u.Position;
            centre /= group.Count;
            Point bearing = default, prior = default;
            foreach (Unit e in near)
            {
                Point d = e.Position - centre;
                bearing += d.Unit / Math.Max(2f, d.Length);
            }
            foreach (Unit u in group) prior += _memory[u.Id].Forward;
            Point forward = bearing.Length > 0.001f ? bearing.Unit : prior.Unit;
            forward = SquareToLine(near, centre, forward);
            if (prior.Length > 0.01f && Point.Dot(prior.Unit, forward) > 0.3f)
                forward = (prior.Unit * 0.8f + forward * 0.2f).Unit;
            foreach (Unit u in group) _memory[u.Id].Forward = forward;
            Point lateral = new Point(-forward.Y, forward.X);

            float Side(Unit u) => Point.Dot(u.Position, lateral);
            float Depth(Unit u) => Point.Dot(u.Position, forward);
            var line = new List<Unit>(group);
            // Remembered slots damp rank swaps so neighbours never cross over.
            float Key(Unit u) => _memory[u.Id].HasSlot ? Side(u) * 0.6f + _memory[u.Id].SlotSide * 0.4f : Side(u);
            line.Sort((a, b) => { int c = Key(a).CompareTo(Key(b)); return c != 0 ? c : a.Id.CompareTo(b.Id); });
            int m = line.Count;
            float ourMin = float.MaxValue, ourMax = float.MinValue;
            foreach (Unit u in line)
            {
                ourMin = Math.Min(ourMin, Side(u));
                ourMax = Math.Max(ourMax, Side(u));
            }

            float firstDepth = float.MaxValue;
            foreach (Unit e in near)
                if (Side(e) >= ourMin - 4f && Side(e) <= ourMax + 4f) firstDepth = Math.Min(firstDepth, Depth(e));
            var front = near.FindAll(e => Depth(e) <= firstDepth + FrontDepth
                && Side(e) >= ourMin - 4f && Side(e) <= ourMax + 4f);
            if (front.Count == 0) front = new List<Unit>(near);
            front.Sort((a, b) => { int c = Side(a).CompareTo(Side(b)); return c != 0 ? c : a.Id.CompareTo(b.Id); });
            int n = front.Count;
            float reach = line[0].Reach;

            // Lay our line onto theirs: spread evenly along their front so every
            // fighter has someone in front of him. A surplus first doubles up in
            // the line, then wraps the ends, and only then waits behind.
            float theirMin = Side(front[0]), theirMax = Side(front[n - 1]), width = theirMax - theirMin;
            int abreast = m <= n ? m : Math.Min(m, Math.Max(n, (int)((width + 1.2f) / 0.95f) + 1));
            int wrapping = Math.Min(m - abreast, 4), wrapLeft = wrapping / 2, waiting = m - abreast - wrapping;
            var reserve = new HashSet<int>();
            if (waiting > 0)
            {
                var rear = new List<Unit>(line);
                rear.Sort((a, b) => { int c = Depth(a).CompareTo(Depth(b)); return c != 0 ? c : a.Id.CompareTo(b.Id); });
                for (int i = 0; i < waiting; i++) reserve.Add(rear[i].Id);
            }

            // Depth of their line at a given point across it.
            float TheirDepth(float side)
            {
                int k = 0;
                while (k < n && Side(front[k]) < side) k++;
                if (k == 0) return Depth(front[0]);
                if (k == n) return Depth(front[n - 1]);
                float a = Side(front[k - 1]), b = Side(front[k]);
                return Depth(front[k - 1]) + (Depth(front[k]) - Depth(front[k - 1])) * (b - a > 0.01f ? (side - a) / (b - a) : 0f);
            }

            var places = new float[m];
            var across = new float[m];
            var matched = new int[m];
            var abreastOfLine = new bool[m];
            float spacing = abreast < 2 ? 0f : m <= n ? Clamp(width / (abreast - 1), MinSpacing, MaxSpacing)
                : Clamp((width + 1.2f) / (abreast - 1), 0.95f, MaxSpacing);
            float first = (theirMin + theirMax) * 0.5f - spacing * (abreast - 1) * 0.5f;
            if (abreast == 1) first = Clamp(Side(line[m / 2]), theirMin, theirMax);
            for (int i = 0, rank = 0, order = 0; i < m; i++)
            {
                float want;
                bool behind = reserve.Contains(line[i].Id), wraps = false;
                if (behind) want = Clamp(Side(line[i]), theirMin, theirMax);
                else
                {
                    if (order < wrapLeft) { want = theirMin - 1.3f - 0.6f * (wrapLeft - 1 - order); wraps = true; }
                    else if (rank < abreast) want = first + spacing * rank++;
                    else { want = theirMax + 1.3f + 0.6f * (order - wrapLeft - abreast); wraps = true; }
                    order++;
                }
                places[i] = Side(line[i]) + Clamp(want - Side(line[i]), -1.2f, 1.2f);
                abreastOfLine[i] = !behind && !wraps;
                // A wrapping fighter stands level with the end man, facing in.
                across[i] = TheirDepth(want) - (wraps ? 0.2f : reach * StandoffFactor) - (behind ? 1.4f : 0f);
                matched[i] = 0;
                for (int k = 1; k < n; k++)
                    if (Math.Abs(Side(front[k]) - want) < Math.Abs(Side(front[matched[i]]) - want)) matched[i] = k;
            }
            // Where numbers allow it, every opponent gets somebody.
            if (m >= n && waiting == 0 && m > 1)
                for (int i = 0; i < m; i++)
                    matched[i] = (int)Math.Round(i * (n - 1) / (float)(m - 1), MidpointRounding.AwayFromZero);
            // Once in contact, slide toward the opponent actually committed to,
            // keeping the order and shoulder room of the line.
            for (int i = 0; i < m; i++)
                if (_units.TryGetValue(line[i].Target, out Unit foe) && hostile(line[i].Team, foe.Team)
                    && (foe.Position - line[i].Position).Length <= reach + 1f)
                    places[i] = Clamp(places[i], Side(foe) - 0.6f, Side(foe) + 0.6f);
            var spread = (float[])places.Clone();
            for (int i = 1; i < m; i++) spread[i] = Math.Max(spread[i], spread[i - 1] + 0.9f);
            for (int i = m - 2; i >= 0; i--) places[i] = Math.Min(places[i], places[i + 1] - 0.9f);
            for (int i = 0; i < m; i++) places[i] = (places[i] + spread[i]) * 0.5f;
            float Shift(int i, float move)
            {
                if (!_units.TryGetValue(line[i].Target, out Unit foe) || !hostile(line[i].Team, foe.Team)
                    || (foe.Position - line[i].Position).Length > reach + 1f) return move;
                float limit = Math.Max(Math.Abs(places[i] - Side(foe)), reach * 0.6f);
                return Clamp(places[i] + move, Side(foe) - limit, Side(foe) + limit) - places[i];
            }
            for (int pass = 0; pass < 2; pass++)
                for (int i = 1; i < m; i++)
                {
                    float excess = places[i] - places[i - 1] - CloseSpacing;
                    if (excess <= 0f || excess > 3f || !abreastOfLine[i] || !abreastOfLine[i - 1]) continue;
                    places[i - 1] += Shift(i - 1, excess * 0.5f);
                    places[i] += Shift(i, -excess * 0.5f);
                }

            int enemyFormed = 0, ourFormed = 0;
            foreach (Unit e in near) if (formed(e.Id)) enemyFormed++;
            foreach (Unit u in line) if (formed(u.Id)) ourFormed++;
            // A broken enemy line is an invitation to collapse on the pieces.
            bool push = m >= 3 && (m >= 1.8f * near.Count
                || (enemyFormed * 2 < near.Count && ourFormed * 2 >= m && m >= 1.35f * near.Count));

            for (int i = 0; i < m; i++)
            {
                Unit u = line[i];
                Memory memory = _memory[u.Id];
                memory.SlotSide = places[i];
                memory.HasSlot = true;
                if (!u.Controlled) continue;

                Unit enemy = front[matched[i]];
                Point target = _units.TryGetValue(u.Target, out Unit committed) && hostile(u.Team, committed.Team)
                    ? committed.Position : enemy.Position;

                int backingNeighbours = 0;
                foreach (Unit ally in group)
                    if (ally.Id != u.Id && now < _memory[ally.Id].BackingUntil
                        && (ally.Position - u.Position).Length <= 2.2f) backingNeighbours++;
                Pressure(u, memory, units, hostile, now, dt);
                memory.Given = Math.Max(0f, memory.Given - 0.2f * dt);
                bool backing = now < memory.BackingUntil;
                float sum = across[i];
                int count = 1;
                for (int k = i - 1; k <= i + 1; k += 2)
                    if (k >= 0 && k < m && Math.Abs(across[k] - across[i]) < 1f) { sum += across[k]; count++; }
                float smooth = sum / count;
                // Far out, stride toward the place; close in, advance with the line.
                float stride = smooth - Depth(u) > 3f ? 2.5f : 1.2f;
                float depth = Clamp(smooth, Depth(u) - 0.7f, Depth(u) + stride);
                // Anchor this step to where it began, not to the fighter's
                // latest position, or each map update orders another retreat.
                if (backing) depth = Math.Min(Depth(u), Point.Dot(memory.BackingFrom, forward) - GiveStep);
                else if (backingNeighbours > 0 && memory.Given < GiveBudget)
                {
                    // The fighters beside a retreating friend give a little with him.
                    depth -= 0.45f;
                    memory.Given += 0.45f * dt;
                }
                Point slot = forward * depth + lateral * memory.SlotSide;
                Mode mode = backing ? Mode.Backing : push ? Mode.Push : Mode.Line;
                float keep = 0f;
                if (FreeToKeepUp(u, memory, forward, units, hostile, dt, out float nearestFoe) && abreastOfLine[i])
                {
                    int mates = 0;
                    for (int k = i - 1; k <= i + 1; k += 2)
                    {
                        if (k < 0 || k >= m || !abreastOfLine[k]
                            || (line[k].Position - u.Position).Length > KeepRange) continue;
                        keep += Depth(line[k]) - Depth(u);
                        mates++;
                    }
                    if (mates > 0) keep /= mates;
                    // Pushing up never means stepping into an enemy.
                    if (keep > 0f) keep = Math.Min(keep, Math.Max(0f, nearestFoe - u.Reach * 0.85f));
                }
                if (TryExposed(u, target, forward, units, hostile, out Point threat))
                    _stations[u.Id] = new Station(Mode.Exposed, slot, forward, enemy.Id, threat);
                else _stations[u.Id] = new Station(mode, slot, forward, enemy.Id, keep: keep);
            }
        }

        // The shoulders come first only while nobody is behind this fighter and
        // he has not been fighting two at once for a while.
        private bool FreeToKeepUp(Unit u, Memory memory, Point forward, List<Unit> units,
            Func<int, int, bool> hostile, float dt, out float nearest)
        {
            nearest = float.MaxValue;
            int onMe = 0;
            bool behind = false;
            foreach (Unit e in units)
            {
                if (!hostile(u.Team, e.Team)) continue;
                Point offset = e.Position - u.Position;
                float d = offset.Length;
                nearest = Math.Min(nearest, d);
                if (d > 2f * u.Reach || d < 0.01f) continue;
                if (Point.Dot(offset / d, forward) < -0.25f) behind = true;
                if (e.Target == u.Id && d <= 1.5f * u.Reach) onMe++;
            }
            memory.Doubled = onMe >= 2 ? Math.Min(LongDouble * 2f, memory.Doubled + dt)
                : Math.Max(0f, memory.Doubled - dt);
            return !behind && memory.Doubled < LongDouble;
        }

        // Warband's fallback: inverse-square local mass builds pressure and a bad
        // exchange (bait, unblocked hit) spikes it. Past the limit the fighter
        // gives ground for a moment, and the shoulders beside him ease back too.
        private void Pressure(Unit u, Memory memory, List<Unit> units, Func<int, int, bool> hostile,
            float now, float dt)
        {
            float allies = 0f, enemies = 0f, nearest = float.MaxValue;
            foreach (Unit other in units)
            {
                if (other.Id == u.Id) continue;
                float d = (other.Position - u.Position).Length;
                if (d > 6f) continue;
                float k = 2f / (2f + d);
                if (hostile(u.Team, other.Team)) { enemies += k * k; nearest = Math.Min(nearest, d); }
                else if (other.Team == u.Team) allies += k * k;
            }
            bool engaged = nearest <= u.Reach + 0.7f;
            if (engaged)
                memory.Pressure += (Next(ref memory.Random) * Clamp(enemies - allies, 0.02f, 0.3f) * 12f + 0.12f) * dt;
            else memory.Pressure = Math.Max(0f, memory.Pressure - 3f * dt);
            if (u.Shaken && !memory.Shaken && engaged) memory.Pressure += 1f + 4f * Next(ref memory.Random);
            memory.Shaken = u.Shaken;
            if (memory.Pressure < PressureLimit || now < memory.BackingUntil) return;
            memory.Pressure = 0f;
            if (memory.Given >= GiveBudget) return;
            memory.Given += 0.8f;
            memory.BackingFrom = u.Position;
            memory.BackingUntil = now + 0.6f + 0.6f * Next(ref memory.Random);
        }

        // Report the exposure, not a destination. Only the local map can
        // validate the route out of the pinch.
        private bool TryExposed(Unit u, Point target, Point forward, List<Unit> units,
            Func<int, int, bool> hostile, out Point threat)
        {
            threat = default;
            Point front = (target - u.Position).Length > 0.01f ? (target - u.Position).Unit : forward;
            float nearest = 2f * u.Reach;
            foreach (Unit e in units)
            {
                if (!hostile(u.Team, e.Team) || e.Id == u.Target) continue;
                Point offset = e.Position - u.Position;
                float d = offset.Length;
                if (d >= nearest || d < 0.01f || Point.Dot(offset / d, front) > -0.35f
                    || !(e.Target == u.Id || (d <= u.Reach && Closing(e.Id, u.Position)))) continue;
                nearest = d;
                threat = e.Position;
            }
            return nearest < 2f * u.Reach;
        }

        // A fighter cut off on his own, not yet in danger, and about to start an
        // outnumbered duel heads for any friend he can reach safely.
        private void UpdateRegroup(Unit u, List<Unit> units, Func<int, int, bool> hostile)
        {
            Memory memory = _memory[u.Id];
            float ally = float.MaxValue, foe = float.MaxValue;
            Unit nearestFoe = default;
            bool threatened = false;
            foreach (Unit other in units)
            {
                if (other.Id == u.Id) continue;
                float d = (other.Position - u.Position).Length;
                if (hostile(u.Team, other.Team))
                {
                    if (d < foe) { foe = d; nearestFoe = other; }
                    if (d <= u.Reach + 0.4f || (other.Target == u.Id && d <= 2f * u.Reach)) threatened = true;
                }
                else if (other.Team == u.Team) ally = Math.Min(ally, d);
            }
            if (threatened || foe > 15f || ally <= (memory.Anchor >= 0 ? 1.7f : LoneRange))
            { memory.Anchor = -1; return; }
            if (memory.Anchor < 0)
            {
                int enemies = 0, friends = 1;
                foreach (Unit other in units)
                {
                    if (other.Id == u.Id) continue;
                    if (hostile(u.Team, other.Team))
                    { if ((other.Position - nearestFoe.Position).Length <= 6f) enemies++; }
                    else if (other.Team == u.Team && (other.Position - u.Position).Length <= 6f) friends++;
                }
                if (enemies < friends) return;
            }

            float best = float.MaxValue;
            Point join = default, joinForward = default;
            int anchor = -1;
            foreach (Unit friend in units)
            {
                if (friend.Id == u.Id || friend.Team != u.Team) continue;
                float distance = (friend.Position - u.Position).Length;
                if (distance > 16f) continue;
                Point facing = default;
                float facingRange = float.MaxValue;
                int company = 0;
                foreach (Unit other in units)
                {
                    float d = (other.Position - friend.Position).Length;
                    if (other.Id != friend.Id && other.Id != u.Id && other.Team == friend.Team && d <= 2.5f) company++;
                    if (hostile(friend.Team, other.Team) && d < facingRange)
                    { facingRange = d; facing = other.Position - friend.Position; }
                }
                if (facing.Length < 0.01f) continue;
                facing = facing.Unit;
                Point across = new Point(-facing.Y, facing.X);
                Point beside = friend.Position + across * (Point.Dot(u.Position - friend.Position, across) < 0f ? -1.2f : 1.2f);
                Point route = beside - u.Position;
                float length = route.Length;
                int exposure = 0;
                foreach (Unit enemy in units)
                {
                    if (!hostile(u.Team, enemy.Team)) continue;
                    Point offset = enemy.Position - u.Position;
                    float t = length > 0.01f ? Clamp(Point.Dot(offset, route) / (length * length), 0f, 1f) : 0f;
                    if ((offset - route * t).Length <= 2f && t > 0.1f) exposure++;
                }
                if (foe <= 4f && length > 0.01f && Point.Dot(route / length, (nearestFoe.Position - u.Position).Unit) < -0.7f)
                    exposure++;
                if (exposure >= 2) continue;
                float cost = distance + 4f * exposure - (facingRange <= friend.Reach + 0.5f ? 1.5f : 0f)
                    - 0.5f * Math.Min(company, 2) - (friend.Id == memory.Anchor ? 1.5f : 0f);
                if (cost < best) { best = cost; anchor = friend.Id; join = beside; joinForward = facing; }
            }
            memory.Anchor = anchor;
            if (anchor < 0) return;
            int assigned = _stations.TryGetValue(u.Id, out Station old) ? old.Assigned : -1;
            _stations[u.Id] = new Station(Mode.Regroup, join, joinForward, assigned);
        }

        // When their front is clearly a line, stand parallel to it.
        private static Point SquareToLine(List<Unit> enemies, Point centre, Point bearing)
        {
            float nearest = float.MaxValue;
            foreach (Unit e in enemies) nearest = Math.Min(nearest, Point.Dot(e.Position - centre, bearing));
            var front = enemies.FindAll(e => Point.Dot(e.Position - centre, bearing) <= nearest + FrontDepth);
            if (front.Count < 3) return bearing;
            Point mean = default;
            foreach (Unit e in front) mean += e.Position;
            mean /= front.Count;
            float xx = 0f, xy = 0f, yy = 0f;
            foreach (Unit e in front)
            {
                Point d = e.Position - mean;
                xx += d.X * d.X; xy += d.X * d.Y; yy += d.Y * d.Y;
            }
            float spread = (float)Math.Sqrt((xx - yy) * (xx - yy) + 4f * xy * xy);
            float along = (xx + yy + spread) * 0.5f, off = (xx + yy - spread) * 0.5f;
            if (along < front.Count || off > along * 0.3f) return bearing;
            double angle = 0.5 * Math.Atan2(2f * xy, xx - yy);
            Point normal = new Point(-(float)Math.Sin(angle), (float)Math.Cos(angle));
            float facing = Point.Dot(normal, bearing);
            return Math.Abs(facing) < 0.6f ? bearing : facing < 0f ? normal * -1f : normal;
        }

        private static uint Seed(int id) => unchecked((uint)id * 0x9e3779b9u + 0x85ebca6bu) | 1u;

        private static float Next(ref uint state)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            return (state >> 8) * (1f / 16777216f);
        }

        private static float Clamp(float v, float min, float max) => Math.Max(min, Math.Min(max, v));
    }
}
