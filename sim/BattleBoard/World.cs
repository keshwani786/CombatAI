using System;
using System.Collections.Generic;
using System.Numerics;

namespace BattleBoard
{
    // The whiteboard world: a bounded rectangle arena, wall obstacles, and
    // circular agents with space-taking bodies. Positions are meters.
    internal sealed class Fighter
    {
        public int Id, Team;
        public Vector2 Pos, Vel, Face, MoveHeading;
        public readonly CombatAI.LocalFootMap Map = new CombatAI.LocalFootMap();
        public CombatAI.ManagedGroupTactics.Point Stick;
        public CombatAI.SpatialFootwork SpatialFootwork;
        public CombatAI.PressureFootwork PressureFootwork;
        public CombatAI.PressureFootwork.Plan PressurePlan;
        public float NextMapScan, MarchSideUntil;
        public int MarchSide;
        public float MoveGoalDistance, MoveProbeDistance;
        public Vector2? Detour;
        public bool Alive = true;
        public int Committed = -1;      // published matrix target
        public float CommittedAt = -99f;
        public Exchange.State Combat;
        public bool PriorityMove;
        public CombatAI.ManagedGroupCoordination.Footwork Footwork;
        public CombatAI.ManagedGroupCoordination.LineRelief LineRelief;
        public CombatAI.ManagedGroupCoordination.ExchangeFootwork ExchangeFootwork;
        public CombatAI.ManagedBattleLine.Keeper LineKeeper;
        public float ShakenUntil;       // baited or struck through the guard
        public bool IsPlayer;           // user-controlled this battle
        public const float Radius = 0.35f;
        public const float Reach = 1.55f;
        public const float MaxSpeed = 3.3f;

        public Fighter(int id, int team, float x, float y)
        {
            Id = id; Team = team; Pos = new Vector2(x, y);
            MoveHeading = Face = team == 1 ? new Vector2(1, 0) : new Vector2(-1, 0);
        }
    }

    internal readonly struct Obstacle
    {
        public readonly float X, Y, W, H;
        public Obstacle(float x, float y, float w, float h) { X = x; Y = y; W = w; H = h; }
        public float Left => X; public float Right => X + W;
        public float Bottom => Y; public float Top => Y + H;
    }

    internal sealed class World
    {
        public const float ArenaW = 64f, ArenaH = 40f;
        public readonly List<Fighter> Agents = new List<Fighter>();
        public readonly List<Obstacle> Obstacles = new List<Obstacle>();
        public float Now;
        public int CommitsThisPass, Flips;
        public int PlayerId = -1;

        public Fighter ById(int id)
        {
            for (int i = 0; i < Agents.Count; i++)
                if (Agents[i].Id == id) return Agents[i];
            return null;
        }

        public string Layout = "line";   // line | offset | scatter | uneven | open

        public void Reset(int perSide, bool obstacles)
        {
            Agents.Clear(); Obstacles.Clear(); Now = 0f; Flips = 0; PlayerId = -1; PinnedId = -1;
            if (obstacles)
            {
                Obstacles.Add(new Obstacle(28f, 8f, 8f, 4f));
                Obstacles.Add(new Obstacle(30f, 27f, 6f, 5f));
                Obstacles.Add(new Obstacle(24f, 18f, 4f, 4f));
            }
            int id = 1;
            float mid = ArenaH / 2f;
            for (int team = 1; team <= 2; team++)
            {
                float x = team == 1 ? 8f : ArenaW - 8f;
                int count = Layout == "uneven" && team == 2 ? Math.Max(1, perSide * 3 / 5) : perSide;
                for (int i = 0; i < count; i++)
                {
                    float y = mid + (i - (count - 1) / 2f) * Math.Min(1.4f, 26f / Math.Max(1, perSide));
                    float jitter = (i % 2) * 1.6f * (team == 1 ? 1 : -1);
                    // offset: flanks start misaligned; scatter: uneven, broken-up sides
                    float px = x + jitter;
                    if (Layout == "offset" && team == 2) y += 7f;
                    if (Layout == "scatter")
                    {
                        px += ((i * 7 + team * 3) % 9) * (team == 1 ? 1.7f : -1.7f);
                        y += (((i * 5 + team) % 7) - 3) * 1.6f;
                    }
                    Agents.Add(new Fighter(id++, team, px, Math.Clamp(y, 2f, ArenaH - 2f)));
                }
            }
            CombatAI.ManagedSuggestCommit.Reset();
        }

        // -- geometry queries -------------------------------------------------
        public static bool SegmentHitsRect(Vector2 a, Vector2 b, Obstacle o)
        {
            // coarse but adequate: sample the segment at fine steps
            int steps = Math.Max(2, (int)((b - a).Length() / 0.2f));
            for (int i = 0; i <= steps; i++)
            {
                Vector2 p = a + (b - a) * (i / (float)steps);
                if (p.X >= o.Left - 0.15f && p.X <= o.Right + 0.15f && p.Y >= o.Bottom - 0.15f && p.Y <= o.Top + 0.15f)
                    return true;
            }
            return false;
        }

        public bool LineOfSight(Vector2 a, Vector2 b)
        {
            foreach (Obstacle o in Obstacles)
                if (SegmentHitsRect(a, b, o)) return false;
            return true;
        }

        // Straight distance, or a one-corner detour estimate when a wall is in
        // the way. Mirrors the mod's nav path-distance idea at whiteboard scale.
        public float PathDistance(Vector2 a, Vector2 b)
        {
            float straight = (b - a).Length();
            Obstacle hit = default;
            bool blocked = false;
            foreach (Obstacle o in Obstacles)
                if (SegmentHitsRect(a, b, o)) { hit = o; blocked = true; break; }
            if (!blocked) return straight;
            float best = float.MaxValue;
            for (int corner = 0; corner < 4; corner++)
            {
                Vector2 c = new Vector2(corner % 2 == 0 ? hit.Left - 0.4f : hit.Right + 0.4f,
                                        corner / 2 == 0 ? hit.Bottom - 0.4f : hit.Top + 0.4f);
                if (!InBounds(c)) continue;
                float d = (c - a).Length() + (b - c).Length();
                if (d < best) best = d;
            }
            return best < float.MaxValue ? best : straight * 3f;
        }

        public static bool InBounds(Vector2 p)
            => p.X > 0.6f && p.X < ArenaW - 0.6f && p.Y > 0.6f && p.Y < ArenaH - 0.6f;

        public int PinnedId = -1;   // drag-held agent: position is user-owned, immovable

        // -- physics ----------------------------------------------------------
        public void Integrate(float dt)
        {
            foreach (Fighter f in Agents)
            {
                if (!f.Alive) continue;
                f.Pos += f.Vel * dt;
                // walls
                f.Pos = new Vector2(Math.Clamp(f.Pos.X, Fighter.Radius + 0.2f, ArenaW - Fighter.Radius - 0.2f),
                                    Math.Clamp(f.Pos.Y, Fighter.Radius + 0.2f, ArenaH - Fighter.Radius - 0.2f));
                // obstacle pushout
                foreach (Obstacle o in Obstacles)
                {
                    float nx = Math.Clamp(f.Pos.X, o.Left, o.Right);
                    float ny = Math.Clamp(f.Pos.Y, o.Bottom, o.Top);
                    var nearest = new Vector2(nx, ny);
                    Vector2 d = f.Pos - nearest;
                    float dist = d.Length();
                    if (dist >= Fighter.Radius) continue;
                    if (dist >= 0.001f)
                    {
                        f.Pos = nearest + d / dist * Fighter.Radius;
                        continue;
                    }
                    // centre inside the rect: exit through the nearest face
                    float dl = f.Pos.X - o.Left, dr = o.Right - f.Pos.X;
                    float db = f.Pos.Y - o.Bottom, dtp = o.Top - f.Pos.Y;
                    float m = Math.Min(Math.Min(dl, dr), Math.Min(db, dtp));
                    if (m == dl) f.Pos = new Vector2(o.Left - Fighter.Radius, f.Pos.Y);
                    else if (m == dr) f.Pos = new Vector2(o.Right + Fighter.Radius, f.Pos.Y);
                    else if (m == db) f.Pos = new Vector2(f.Pos.X, o.Bottom - Fighter.Radius);
                    else f.Pos = new Vector2(f.Pos.X, o.Top + Fighter.Radius);
                }
            }
            // agent-agent separation: every body takes space
            for (int i = 0; i < Agents.Count; i++)
            {
                if (!Agents[i].Alive) continue;
                for (int j = i + 1; j < Agents.Count; j++)
                {
                    if (!Agents[j].Alive) continue;
                    Vector2 d = Agents[j].Pos - Agents[i].Pos;
                    float dist = d.Length();
                    float min = Fighter.Radius * 2f;
                    if (dist < min && dist > 0.0001f)
                    {
                        Vector2 push = d / dist * ((min - dist) * 0.5f);
                        // a drag-pinned agent cannot be pushed: the other body takes the full push
                        if (Agents[i].Id == PinnedId) Agents[j].Pos += push * 2f;
                        else if (Agents[j].Id == PinnedId) Agents[i].Pos -= push * 2f;
                        else { Agents[i].Pos -= push; Agents[j].Pos += push; }
                    }
                    else if (dist <= 0.0001f)
                    {
                        Agents[i].Pos += new Vector2(0.02f * i, 0.02f * j);
                    }
                }
            }
        }
    }
}
