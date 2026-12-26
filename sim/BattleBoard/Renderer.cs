using System;
using System.Collections.Generic;
using System.Numerics;
using CombatAI;
using Raylib_cs;

namespace BattleBoard
{
    // Top-down whiteboard: meters -> pixels, agents as oriented triangles,
    // commitments as join lines, facing as a longer nose tick.
    internal sealed class Renderer
    {
        public const int ScreenW = 1300, ScreenH = 880;
        private string _notice = "";
        private double _noticeUntil;

        public void ShowNotice(string text)
        {
            _notice = text;
            _noticeUntil = Raylib.GetTime() + 3.0;
        }
        private const float HudH = 100f;
        public float Scale => Math.Min(ScreenW / (World.ArenaW + 2f), (ScreenH - HudH) / (World.ArenaH + 2f));
        private Vector2 Origin => new Vector2(Scale, Scale);

        public Vector2 ToScreen(Vector2 world)
            => new Vector2(Origin.X + world.X * Scale, ScreenH - HudH - (Origin.Y + world.Y * Scale));

        public Vector2 ToWorld(Vector2 screen)
            => new Vector2((screen.X - Origin.X) / Scale, (ScreenH - HudH - Origin.Y - screen.Y) / Scale);

        private static readonly Color Team1 = new Color(18, 112, 91, 255);     // green
        private static readonly Color Team2 = new Color(193, 84, 45, 255);     // red-orange
        private static readonly Color Paper = new Color(251, 247, 239, 255);
        private static readonly Color Ink = new Color(23, 42, 34, 255);
        private static readonly Color ReadyInk = new Color(219, 148, 20, 255);
        private static readonly Color ReleaseInk = new Color(190, 29, 96, 255);
        private static readonly Color BlockInk = new Color(37, 108, 198, 255);
        private static readonly Color RecoveryInk = new Color(123, 131, 143, 255);

        private void DrawLocalMap(Fighter fighter)
        {
            LocalFootMap map = fighter.Map;
            var (cx, cy) = LocalFootMap.CellAt(map.Position);
            const int extent = (int)(LocalFootMap.NearbyRange / LocalFootMap.CellSize);
            const float cell = LocalFootMap.CellSize;
            Color grid = new Color(108, 112, 105, 60);
            for (int i = -extent; i <= extent + 1; i++)
            {
                Raylib.DrawLineEx(ToScreen(new Vector2((cx + i) * cell, (cy - extent) * cell)),
                    ToScreen(new Vector2((cx + i) * cell, (cy + extent + 1) * cell)), 1f, grid);
                Raylib.DrawLineEx(ToScreen(new Vector2((cx - extent) * cell, (cy + i) * cell)),
                    ToScreen(new Vector2((cx + extent + 1) * cell, (cy + i) * cell)), 1f, grid);
            }
            DrawCell(cx, cy, new Color(214, 163, 39, 115));
            foreach (var body in map.Occupants)
            {
                var (x, y) = LocalFootMap.CellAt(body.Position);
                DrawCell(x, y, body.Hostile ? new Color(193, 84, 45, 125) : new Color(18, 112, 91, 125));
            }
            Raylib.DrawLineEx(ToScreen(fighter.Pos), ToScreen(fighter.Pos + fighter.MoveHeading * 1.2f),
                2f, BlockInk);
            var plan = fighter.PressurePlan;
            if (plan.Look.Length > 0.01f)
            {
                Vector2 at = ToScreen(fighter.Pos);
                Vector2 look = new Vector2(plan.Look.X, plan.Look.Y);
                Raylib.DrawLineEx(at, ToScreen(fighter.Pos + look * 1.6f), 2f, ReleaseInk);
                if (plan.Step.Length > 0.01f)
                {
                    Vector2 exit = ToScreen(fighter.Pos + new Vector2(plan.Step.X, plan.Step.Y));
                    Raylib.DrawLineEx(at, exit, 2f, ReadyInk);
                    Raylib.DrawCircleV(exit, 4f, ReadyInk);
                }
            }
        }

        private void DrawCell(int x, int y, Color color)
        {
            float cell = LocalFootMap.CellSize;
            Vector2 p = ToScreen(new Vector2(x * cell, (y + 1) * cell));
            Raylib.DrawRectangleRec(new Rectangle(p.X, p.Y, cell * Scale, cell * Scale), color);
        }

        public void Draw(World w, Targeting targeting, int selectedId, bool playerMode, bool paused, string[] phases, int pinnedId = -1, bool showGroups = false, bool showContact = true, float speed = 1f, bool showSlots = true)
        {
            Raylib.BeginDrawing();
            Raylib.ClearBackground(Paper);

            // arena
            Vector2 a0 = ToScreen(new Vector2(0, 0)), a1 = ToScreen(new Vector2(World.ArenaW, World.ArenaH));
            Raylib.DrawRectangleLinesEx(new Rectangle(a0.X, a1.Y, a1.X - a0.X, a0.Y - a1.Y), 3, Color.DarkGray);

            // obstacles
            foreach (Obstacle o in w.Obstacles)
            {
                Vector2 p0 = ToScreen(new Vector2(o.X, o.Y + o.H));
                Vector2 p1 = ToScreen(new Vector2(o.X + o.W, o.Y));
                Raylib.DrawRectangleRec(new Rectangle(p0.X, p0.Y, p1.X - p0.X, p1.Y - p0.Y), new Color(120, 120, 110, 255));
                Raylib.DrawRectangleLinesEx(new Rectangle(p0.X, p0.Y, p1.X - p0.X, p1.Y - p0.Y), 1.5f, Color.DarkGray);
            }

            if (showContact)
                DrawContactLines(targeting);
            if (w.ById(selectedId) is Fighter mapped && mapped.Alive)
                DrawLocalMap(mapped);
            DrawFormations(w, targeting);
            if (showGroups)
                DrawGroupHulls(w, targeting);
            var groupCounts = new Dictionary<int, int>();
            foreach (var frame in targeting.Frontline.Frames.Values)
                groupCounts[frame.Core] = groupCounts.TryGetValue(frame.Core, out int n) ? n + 1 : 1;

            // commitment lines (under bodies)
            foreach (Fighter f in w.Agents)
            {
                if (!f.Alive || f.Committed < 0) continue;
                Fighter t = w.ById(f.Committed);
                if (t == null || !t.Alive) continue;
                Color c = f.Team == 1 ? new Color(18, 112, 91, 70) : new Color(193, 84, 45, 70);
                Raylib.DrawLineEx(ToScreen(f.Pos), ToScreen(t.Pos), 1.5f, c);
            }

            // line slots: where the fighting line wants each fighter to stand
            if (showSlots)
                foreach (Fighter f in w.Agents)
                {
                    if (!f.Alive || f.IsPlayer || !targeting.GroupOrders.TryGetOrder(f.Id, out var order)
                        || !order.Station.Active) continue;
                    Vector2 slot = ToScreen(new Vector2(order.Station.Slot.X, order.Station.Slot.Y));
                    Color mark = SlotColor(order.Station.Mode);
                    Raylib.DrawLineEx(ToScreen(f.Pos), slot, 1f, mark);
                    Raylib.DrawLineEx(slot - new Vector2(3, 0), slot + new Vector2(3, 0), 1.5f, mark);
                    Raylib.DrawLineEx(slot - new Vector2(0, 3), slot + new Vector2(0, 3), 1.5f, mark);
                }

            // agents
            foreach (Fighter f in w.Agents)
            {
                if (!f.Alive) continue;
                Vector2 c = ToScreen(f.Pos);
                float r = Fighter.Radius * Scale;
                Color body = f.Team == 1 ? Team1 : Team2;

                // arrow body: an isoceles triangle pointing along the facing
                // direction -- unmistakable even inside a dense melee.
                // Screen space is Y-flipped versus world space: the direction
                // vector must be flipped too or every arrow draws mirrored.
                Vector2 fwdW = f.Face.LengthSquared() > 0.001f ? Vector2.Normalize(f.Face) : new Vector2(1, 0);
                Vector2 fwd = new Vector2(fwdW.X, -fwdW.Y);
                Vector2 perp = new Vector2(-fwd.Y, fwd.X);
                Vector2 tip = c + fwd * (r * 2.2f);
                Vector2 baseL = c - fwd * (r * 0.9f) + perp * (r * 1.05f);
                Vector2 baseR = c - fwd * (r * 0.9f) - perp * (r * 1.05f);
                // raylib needs counter-clockwise winding in screen space
                float cross = (baseL.X - tip.X) * (baseR.Y - tip.Y) - (baseL.Y - tip.Y) * (baseR.X - tip.X);
                if (cross < 0f) (baseL, baseR) = (baseR, baseL);
                Raylib.DrawTriangle(tip, baseL, baseR, body);
                Raylib.DrawTriangleLines(tip, baseL, baseR, Ink);
                Raylib.DrawCircleV(c, r * 0.45f, body);
                if (f.Combat.Phase != Exchange.Stage.Approach)
                {
                    Color state = f.Combat.Phase switch
                    {
                        Exchange.Stage.Release => ReleaseInk,
                        Exchange.Stage.Block => BlockInk,
                        Exchange.Stage.Recover => RecoveryInk,
                        _ => ReadyInk
                    };
                    Vector2 badge = c + new Vector2(r + 3, -r - 3);
                    Raylib.DrawCircleV(badge, 5f, Paper);
                    Raylib.DrawCircleV(badge, 3.8f, state);
                }
                // A brief trail makes fast exchanges readable without lengthening the FSM.
                if (f.Combat.Releases > 0 && w.Now - f.Combat.LastSwingAt < 0.32f)
                    Raylib.DrawLineEx(tip, tip + fwd * 7f, 3f, ReleaseInk);
                if (f.Combat.Blocks > 0 && w.Now - f.Combat.LastBlockAt < 0.32f)
                    Raylib.DrawLineEx(tip - perp * 6f, tip + perp * 6f, 3f, BlockInk);

                // velocity whisker (short, thin)
                if (f.Vel.LengthSquared() > 0.05f)
                {
                    Vector2 velW = Vector2.Normalize(f.Vel);
                    Vector2 velTip = c + new Vector2(velW.X, -velW.Y) * (r * 1.4f);
                    Raylib.DrawLineEx(c, velTip, 1f, new Color(80, 80, 200, 160));
                }

                if (f.Id == selectedId)
                    Raylib.DrawCircleLines((int)c.X, (int)c.Y, r + 4, Color.Gold);
                if (f.Id == pinnedId)
                    Raylib.DrawCircleLines((int)c.X, (int)c.Y, r + 8, Color.SkyBlue);
                if (f.IsPlayer)
                {
                    Raylib.DrawCircleLines((int)c.X, (int)c.Y, r + 7, Color.Purple);
                    Raylib.DrawText("YOU", (int)c.X - 11, (int)c.Y - (int)r - 18, 12, Color.Purple);
                }

                // group membership as text -- readable even with circles off
                if (targeting.Frontline.Frames.TryGetValue(f.Id, out var fr))
                {
                    bool grouped = groupCounts[fr.Core] > 1;
                    bool super = grouped && targeting.Frontline.SuperEffectiveKey.TryGetValue(fr.Core, out int sk)
                        && targeting.Frontline.EffectiveOf.TryGetValue(f.Id, out int eff) && eff == sk;
                    string glabel = grouped ? $"g{fr.Core}" + (super ? "*" : "") : "-";
                    Raylib.DrawText(glabel, (int)c.X - 8, (int)c.Y + (int)r + 4, 11,
                        grouped ? new Color(90, 90, 90, 220) : new Color(180, 180, 180, 200));
                }
            }

            DrawHud(w, targeting, selectedId, playerMode, paused, phases, speed);
            Raylib.EndDrawing();
        }

        // -- perception overlay ------------------------------------------------
        // Groups are circles, not lines: the formation polylines tangled
        // visually with the contact borders. Each group gets a distinct hue;
        // disordered groups are dashed orange. Membership is ALSO written
        // under each agent as text, so the circles are a backup view.
        private static readonly Color[] GroupPalette =
        {
            new Color(60, 160, 220, 170),   // blue
            new Color(150, 90, 200, 170),   // purple
            new Color(30, 170, 130, 170),   // teal
            new Color(210, 120, 160, 170),  // pink
            new Color(140, 170, 50, 170),   // lime
            new Color(200, 160, 60, 170),   // ochre
        };

        private static Color SlotColor(CombatAI.ManagedBattleLine.Mode mode) => mode switch
        {
            CombatAI.ManagedBattleLine.Mode.Push => new Color(200, 60, 40, 200),
            CombatAI.ManagedBattleLine.Mode.Backing => new Color(220, 150, 20, 220),
            CombatAI.ManagedBattleLine.Mode.Exposed => new Color(170, 40, 170, 220),
            CombatAI.ManagedBattleLine.Mode.Regroup => new Color(40, 90, 200, 220),
            _ => new Color(80, 80, 80, 120)
        };

        private Color GroupColor(int key) => GroupPalette[Math.Abs(key * 37) % GroupPalette.Length];

        // Join only detected formation members, along their local lateral axis.
        private void DrawFormations(World w, Targeting targeting)
        {
            var fragments = new Dictionary<int, List<Fighter>>();
            foreach (Fighter f in w.Agents)
            {
                if (!f.Alive) continue;
                if (!targeting.Frontline.EffectiveOf.TryGetValue(f.Id, out int key)) continue;
                if (!targeting.Frontline.Frames.TryGetValue(f.Id, out var fr) || !fr.InFormation) continue;
                if (!fragments.TryGetValue(key, out var list)) fragments[key] = list = new List<Fighter>();
                list.Add(f);
            }
            foreach (KeyValuePair<int, List<Fighter>> kv in fragments)
            {
                var members = kv.Value;
                if (members.Count < 2) continue;
                var frame = targeting.Frontline.Frames[members[0].Id];
                var forward = targeting.Frontline.EffectiveForward[kv.Key];
                var lat = new Vector2(-forward.Y, forward.X);
                members.Sort((a, b) => Vector2.Dot(a.Pos, lat).CompareTo(Vector2.Dot(b.Pos, lat)));
                Color col = GroupColor(frame.Core);
                for (int i = 1; i < members.Count; i++)
                    Raylib.DrawLineEx(ToScreen(members[i - 1].Pos), ToScreen(members[i].Pos), 3f, col);
            }
        }

        private void DrawGroupHulls(World w, Targeting targeting)
        {
            var groups = new Dictionary<int, List<Fighter>>();
            foreach (Fighter f in w.Agents)
            {
                if (!f.Alive) continue;
                if (!targeting.Frontline.Frames.TryGetValue(f.Id, out var frame)) continue;
                if (!groups.TryGetValue(frame.Core, out var list))
                    groups[frame.Core] = list = new List<Fighter>();
                list.Add(f);
            }
            foreach (KeyValuePair<int, List<Fighter>> kv in groups)
            {
                var members = kv.Value;
                // a group is at least two teammates close together; a lone
                // agent is a single entity -- small grey ring only
                if (members.Count == 1)
                {
                    Vector2 sp = ToScreen(members[0].Pos);
                    Raylib.DrawCircleLines((int)sp.X, (int)sp.Y, 11f, new Color(200, 200, 200, 110));
                    continue;
                }
                // the circle wraps the FORMED line; outliers are ringed
                // separately and must not inflate it
                var shaped = members.FindAll(f =>
                    !targeting.Frontline.Frames.TryGetValue(f.Id, out var fr) || fr.InFormation);
                if (shaped.Count == 0) shaped = members;
                Vector2 centre = Vector2.Zero;
                foreach (Fighter f in shaped) centre += f.Pos;
                centre /= shaped.Count;
                float radius = 0f;
                foreach (Fighter f in shaped)
                    radius = Math.Max(radius, Vector2.Distance(f.Pos, centre));
                radius = (radius + 0.7f) * Scale;

                // group type per the effective-group model: complete = every
                // member in one formation; otherwise fragmented -- but a group
                // with a SUPER effective fragment still has an unbroken line
                // core and can hold a line of contact
                bool complete = targeting.Frontline.CompleteGroups.Contains(kv.Key);
                bool hasSuper = targeting.Frontline.SuperGroups.Contains(kv.Key);
                Color col = GroupColor(kv.Key);
                if (!complete && !hasSuper) col = new Color(150, 150, 150, 170);
                Vector2 sc = ToScreen(centre);
                Raylib.DrawCircleLines((int)sc.X, (int)sc.Y, radius, col);
                Raylib.DrawCircleLines((int)sc.X, (int)sc.Y, radius - 2f, col);
                string kind = complete ? "complete" : hasSuper ? "super-effective" : "fragmented";
                Raylib.DrawText(kind, (int)sc.X - 34, (int)sc.Y - 6, 12, col);

                // outliers: still members, off the formation -- open ring
                foreach (Fighter f in members)
                {
                    if (!targeting.Frontline.Frames.TryGetValue(f.Id, out var frame) || frame.InFormation) continue;
                    Vector2 fp = ToScreen(f.Pos);
                    Raylib.DrawCircleLines((int)fp.X, (int)fp.Y, 9f, new Color(230, 126, 20, 160));
                }
            }
        }

        private void DrawContactLines(Targeting targeting)
        {
            foreach (var seg in targeting.ContactLines)
            {
                var gold = new Color(214, 158, 46, 220);
                for (int i = 1; i < seg.Points.Length; i++)
                {
                    Vector2 a = ToScreen(new Vector2(seg.Points[i - 1].X, seg.Points[i - 1].Y));
                    Vector2 b = ToScreen(new Vector2(seg.Points[i].X, seg.Points[i].Y));
                    Raylib.DrawLineEx(a, b, 4f, gold);
                }
                // endpoint caps
                Vector2 first = ToScreen(new Vector2(seg.Points[0].X, seg.Points[0].Y));
                Vector2 last = ToScreen(new Vector2(seg.Points[^1].X, seg.Points[^1].Y));
                Raylib.DrawCircleV(first, 3.5f, gold);
                Raylib.DrawCircleV(last, 3.5f, gold);
            }
        }

        private void DrawHud(World w, Targeting targeting, int selectedId, bool playerMode, bool paused, string[] phases, float speed)
        {
            int y = ScreenH - 92;
            Raylib.DrawRectangle(0, y - 6, ScreenW, 98, new Color(237, 242, 232, 255));
            int alive1 = 0, alive2 = 0, committed = 0;
            foreach (Fighter f in w.Agents)
            {
                if (!f.Alive) continue;
                if (f.Team == 1) alive1++; else alive2++;
                if (f.Committed >= 0) committed++;
            }
            Raylib.DrawText($"t={w.Now:F1}s   {speed:0.##}x   green {alive1} vs red {alive2}   committed {committed}   flips {w.Flips}" +
                $"   {(paused ? "PAUSED  " : "")}{(playerMode ? "PLAYER MODE" : "ALL-AI MODE")}",
                14, y, 18, Ink);
            Raylib.DrawText($"fps {Raylib.GetFPS()}   {targeting.LastPassSummary}" +
                (targeting.PlayerFocusTarget >= 0 ? $"   player focus=#{targeting.PlayerFocusTarget}" : ""),
                14, y + 24, 15, Color.DarkGray);

            string keys = "[Space] pause  [.] step  [+/-] speed  [G] groups  [C] contact  [F] slots  [L] layout  [P] player  [R] reset";
            Raylib.DrawText(keys, 14, y + 46, 15, Color.DarkGray);
            DrawCombatKey("Ready / Hold", ScreenW - 326, y + 46, ReadyInk);
            DrawCombatKey("Release", ScreenW - 210, y + 46, ReleaseInk);
            DrawCombatKey("Block", ScreenW - 133, y + 46, BlockInk);
            DrawCombatKey("Recover", ScreenW - 72, y + 46, RecoveryInk);
            bool cleared = Raylib.GetTime() < _noticeUntil, hover = ClearLogsClicked(Raylib.GetMousePosition());
            if (cleared || hover)
                Raylib.DrawRectangle(ScreenW - 140, y, 126, 24, cleared ? Color.DarkBlue : new Color(200, 214, 240, 255));
            Raylib.DrawText(cleared ? "CLEARED" : "CLEAR LOGS", ScreenW - 130, y + 4, 15, cleared ? Color.White : Color.DarkBlue);
            Raylib.DrawRectangleLines(ScreenW - 140, y, 126, 24, Color.DarkBlue);
            if (cleared)
                Raylib.DrawText(_notice, ScreenW - 152 - Raylib.MeasureText(_notice, 15), y + 4, 15, Color.DarkBlue);

            if (selectedId >= 0)
            {
                Fighter s = w.ById(selectedId);
                if (s != null && s.Alive)
                {
                    string phase = selectedId < phases.Length ? phases[selectedId] : "?";
                    string info = $"#{s.Id} team{s.Team} pos({s.Pos.X:F1},{s.Pos.Y:F1}) committed=#{(s.Committed >= 0 ? s.Committed.ToString() : "-")} move={phase} combat={s.Combat.Phase}";
                    if (targeting.GroupOrders.TryGetOrder(s.Id, out var order))
                        info += $"   {order.Stage} toward g{order.Opponent}" + (order.Station.Active
                            ? $"   line:{order.Station.Mode} matchup=#{order.Station.Assigned}" : "");
                    Raylib.DrawText(info, 14, y + 68, 15, Ink);
                    Raylib.DrawText("KILL", ScreenW - 90, y + 66, 18, Color.Maroon);
                    Raylib.DrawRectangleLines(ScreenW - 100, y + 62, 86, 26, Color.Maroon);
                }
                else
                    Raylib.DrawText("(dead - click another or press R)", 14, y + 68, 15, Color.DarkGray);
            }
        }

        private static void DrawCombatKey(string label, int x, int y, Color color)
        {
            Raylib.DrawCircle(x, y + 7, 3.8f, color);
            Raylib.DrawText(label, x + 8, y, 14, Ink);
        }

        public bool KillButtonClicked(Vector2 mouse)
            => mouse.X >= ScreenW - 100 && mouse.X <= ScreenW - 14
                && mouse.Y >= ScreenH - 92 + 56 && mouse.Y <= ScreenH - 92 + 82;

        public bool ClearLogsClicked(Vector2 mouse)
        {
            int y = ScreenH - 92;
            return mouse.X >= ScreenW - 140 && mouse.X <= ScreenW - 14
                && mouse.Y >= y && mouse.Y <= y + 24;
        }
    }
}
