using System;
using System.Collections.Generic;
using System.Numerics;
using Raylib_cs;

namespace BattleBoard
{
    // BattleBoard — a whiteboard for the real CombatAI target/movement/facing
    // systems. Windowed: dotnet run. Headless smoke: dotnet run -- --headless [seconds] [perSide]
    internal static class Program
    {
        private static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--check-exchange")
                return ExchangeChecks.Run();
            if (args.Length > 0 && args[0] == "--check-footwork")
                return FootworkChecks.Run();
            if (args.Length > 0 && args[0] == "--headless")
            {
                float seconds = args.Length > 1 ? float.Parse(args[1]) : 60f;
                int perSide = args.Length > 2 ? int.Parse(args[2]) : 8;
                float killEvery = args.Length > 3 ? float.Parse(args[3]) : 0f;
                string layout = args.Length > 4 ? args[4] : "line";
                return Headless(seconds, perSide, killEvery, layout);
            }
            // run.bat [perSide] [layout]
            Windowed(args.Length > 0 && int.TryParse(args[0], out int size) ? size : 8,
                args.Length > 1 ? args[1] : "line");
            return 0;
        }

        // ------------------------------------------------------------------
        // Headless smoke run: no window, fixed-step, prints behavior metrics.
        // ------------------------------------------------------------------
        private static int Headless(float seconds, int perSide, float killEvery = 0f, string layout = "line")
        {
            var w = new World();
            var targeting = new Targeting();
            w.Layout = layout;
            w.Reset(perSide, obstacles: false);
            targeting.Reset();
            SimLog.Open();
            var metrics = new Metrics();
            SimLog.Write($"headless perSide={perSide} seconds={seconds} killEvery={killEvery}");

            const float dt = 1f / 60f;
            var phases = new string[256];
            var lastPhase = new string[phases.Length];
            int presses = 0, giveGround = 0, outside = 0, repairs = 0;
            var lastMotion = new (Vector2 velocity, int target, int tick, string phase)[phases.Length];
            var reversals = new SortedDictionary<string, int>();
            int ticks = (int)(seconds / dt);
            float firstContact = -1f;
            float nextKill = -1f;
            int kills = 0;
            var rng = new Random(7);
            for (int tick = 0; tick < ticks; tick++)
            {
                StepWorld(w, targeting, null, dt, phases);
                foreach (Fighter f in w.Agents)
                {
                    if (!f.Alive || phases[f.Id] == lastPhase[f.Id]) continue;
                    lastPhase[f.Id] = phases[f.Id];
                    if (phases[f.Id] == "exchange-press") presses++;
                    else if (phases[f.Id] == "exchange-give") giveGround++;
                    else if (phases[f.Id] == "exchange-outside") outside++;
                    else if (phases[f.Id] == "formation-repair") repairs++;
                }

                if (tick % 6 == 0)
                    foreach (Fighter a in w.Agents)
                    {
                        if (!a.Alive || a.Vel.LengthSquared() < 0.09f) continue;
                        var last = lastMotion[a.Id];
                        if (last.phase != null && tick - last.tick <= 18 && a.Committed == last.target
                            && Vector2.Dot(a.Vel, last.velocity) < -0.5f * a.Vel.Length() * last.velocity.Length())
                        {
                            string label = last.phase == phases[a.Id] ? last.phase : $"{last.phase}->{phases[a.Id]}";
                            reversals[label] = reversals.TryGetValue(label, out int count) ? count + 1 : 1;
                        }
                        lastMotion[a.Id] = (a.Vel, a.Committed, tick, phases[a.Id]);
                    }

                // simulated kills: after contact, a random committed fighter in
                // reach of its victim dies every killEvery seconds
                if (killEvery > 0f && firstContact >= 0f)
                {
                    if (nextKill < 0f) nextKill = firstContact + 2f;
                    if (w.Now >= nextKill)
                    {
                        nextKill = w.Now + killEvery;
                        var eligible = new System.Collections.Generic.List<Fighter>();
                        foreach (Fighter a in w.Agents)
                            if (a.Alive && a.Committed >= 0 && w.ById(a.Committed) is Fighter v
                                && v.Alive && (v.Pos - a.Pos).Length() < 4f)
                                eligible.Add(a);
                        if (eligible.Count > 0)
                        {
                            // the victim kills the attacker: remove the ATTACKER's target sometimes, attacker other times
                            Fighter casualty = eligible[rng.Next(eligible.Count)];
                            if (rng.Next(2) == 0 && w.ById(casualty.Committed) is Fighter vv) casualty = vv;
                            Kill(w, casualty.Id);
                            kills++;
                        }
                    }
                }

                // contact detection
                if (firstContact < 0f)
                    foreach (Fighter a in w.Agents)
                    {
                        if (!a.Alive) continue;
                        foreach (Fighter e in w.Agents)
                            if (e.Alive && e.Team != a.Team && (e.Pos - a.Pos).Length() < 4f)
                            { firstContact = w.Now; goto contactDone; }
                    }
                contactDone:;
                if (firstContact >= 0f && tick % 30 == 0) metrics.Sample(w);

                if (tick % 300 == 0 || tick == ticks - 1)
                {
                    ReportHeadless(w, targeting, tick * dt);
                    SimLog.Snapshot(w, targeting, phases);
                }
            }
            SimLog.Write(TemporarySwitchLine());
            SimLog.Write(metrics.ToString());
            SimLog.Close();
            Console.WriteLine(metrics.ToString());

            // summary metrics
            int committed = 0, alive = 0, releases = 0, blocks = 0;
            foreach (Fighter a in w.Agents)
            {
                if (a.Alive) { alive++; if (a.Committed >= 0) committed++; }
                releases += a.Combat.Releases;
                blocks += a.Combat.Blocks;
            }
            Console.WriteLine($"SMOKE perSide={perSide} seconds={seconds:F0} firstContact={firstContact:F1}s " +
                $"alive={alive} committed={committed} flips={w.Flips} passes={targeting.Pass} kills={kills}");
            Console.WriteLine($"EXCHANGE simulated: releases={releases} blocks={blocks}");
            Console.WriteLine(TemporarySwitchLine());
            Console.WriteLine($"FOOTWORK press={presses} give-ground={giveGround} outside={outside} formation-repair={repairs}");
            MeasureCohesion(w, out float span1, out float span2, out float medAlly);
            Console.WriteLine($"COHESION end: team1-span={span1:F1}m team2-span={span2:F1}m median-nearest-ally={medAlly:F1}m");
            Console.WriteLine($"REVERSALS same-target (120+ degrees within 0.3s): {string.Join(", ", reversals)}");
            foreach (Fighter a in w.Agents)
            {
                if (!a.Alive) continue;
                string phase = a.Id < phases.Length ? phases[a.Id] : "?";
                string victim = a.Committed >= 0 && w.ById(a.Committed) is Fighter vt && vt.Alive
                    ? $" victim=#{a.Committed} dist={(vt.Pos - a.Pos).Length():F2}" : "";
                bool hasFrame = targeting.Frontline.Frames.TryGetValue(a.Id, out CombatAI.ManagedGroupTactics.Frame fr);
                string frame = hasFrame ? $" line[g={fr.Group} members={fr.Members} contact={fr.Contact} rejoin={fr.Rejoining} nearestAlly={fr.NearestAlly:F1}]" : " no-line";
                Console.WriteLine($"    #{a.Id} t{a.Team} pos({a.Pos.X:F1},{a.Pos.Y:F1}) phase={phase} committed=#{a.Committed}{victim}{frame}");
            }
            return 0;
        }

        private static string TemporarySwitchLine()
            => $"[TEMP-STATS] attempts={CombatAI.ManagedSuggestCommit.TemporaryAttempts} simulatedSuccesses={CombatAI.ManagedSuggestCommit.TemporarySuccesses}";

        private static void ReportHeadless(World w, Targeting targeting, float t)
        {
            int c1 = 0, c2 = 0;
            foreach (Fighter a in w.Agents)
                if (a.Alive && a.Committed >= 0) { if (a.Team == 1) c1++; else c2++; }
            MeasureCohesion(w, out float span1, out float span2, out float medAlly);
            float distSum = 0f; int distN = 0; int inReach = 0;
            foreach (Fighter a in w.Agents)
                if (a.Alive && a.Committed >= 0 && w.ById(a.Committed) is Fighter vt && vt.Alive)
                {
                    float d = (vt.Pos - a.Pos).Length();
                    distSum += d; distN++;
                    if (d <= Fighter.Reach * 1.15f) inReach++;
                }
            // facing accuracy: angle between look direction and victim bearing
            int faceOk = 0, faceN = 0; float faceErrSum = 0f;
            foreach (Fighter a in w.Agents)
                if (a.Alive && a.Committed >= 0 && w.ById(a.Committed) is Fighter vf && vf.Alive)
                {
                    Vector2 bearing = vf.Pos - a.Pos;
                    if (bearing.LengthSquared() < 0.001f) continue;
                    float dot = Vector2.Dot(Vector2.Normalize(bearing), Vector2.Normalize(a.Face));
                    float deg = MathF.Acos(Math.Clamp(dot, -1f, 1f)) * 180f / MathF.PI;
                    faceErrSum += deg; faceN++;
                    if (deg <= 30f) faceOk++;
                }
            string faceStr = faceN > 0 ? $" faceErr={(faceErrSum / faceN):F0}deg faceOk30={faceOk}/{faceN}" : "";
            string reachStr = (distN > 0 ? $"meanDistToVictim={distSum / distN:F1} inReach={inReach}/{distN}" : "no-commitments") + faceStr;
            Console.WriteLine($"  t={t:F1}s committed t1={c1} t2={c2} span1={span1:F1} span2={span2:F1} " +
                $"medAlly={medAlly:F1} {reachStr} [{targeting.LastPassSummary}]");
        }

        private static void MeasureCohesion(World w, out float span1, out float span2, out float medianNearestAlly)
        {
            span1 = TeamSpan(w, 1);
            span2 = TeamSpan(w, 2);
            var nearest = new System.Collections.Generic.List<float>();
            foreach (Fighter a in w.Agents)
            {
                if (!a.Alive) continue;
                float best = float.MaxValue;
                foreach (Fighter b in w.Agents)
                    if (b.Alive && b.Team == a.Team && b.Id != a.Id)
                        best = Math.Min(best, (b.Pos - a.Pos).Length());
                if (best < float.MaxValue) nearest.Add(best);
            }
            nearest.Sort();
            medianNearestAlly = nearest.Count > 0 ? nearest[nearest.Count / 2] : 0f;
        }

        private static string CohesionLine(World w, Targeting targeting)
        {
            MeasureCohesion(w, out float span1, out float span2, out float medAlly);
            int committed = 0, alive = 0;
            foreach (Fighter a in w.Agents)
                if (a.Alive) { alive++; if (a.Committed >= 0) committed++; }
            return $"alive={alive} committed={committed} span1={span1:F1} span2={span2:F1} medAlly={medAlly:F1} flips={w.Flips} [{targeting.LastPassSummary}]";
        }

        private static float TeamSpan(World w, int team)
        {
            float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
            int n = 0;
            foreach (Fighter a in w.Agents)
            {
                if (!a.Alive || a.Team != team) continue;
                n++;
                minX = Math.Min(minX, a.Pos.X); maxX = Math.Max(maxX, a.Pos.X);
                minY = Math.Min(minY, a.Pos.Y); maxY = Math.Max(maxY, a.Pos.Y);
            }
            if (n == 0) return 0f;
            return Math.Max(maxX - minX, maxY - minY);
        }

        // ------------------------------------------------------------------
        // Shared world step: targeting passes, movement, facing, physics.
        // playerInput: null in all-AI/headless; else (moveDir, lookDir).
        // ------------------------------------------------------------------
        internal static void StepWorld(World w, Targeting targeting, (Vector2 move, Vector2 look)? playerInput,
            float dt, string[] phases)
        {
            targeting.UpdateFrontline(w);
            targeting.UpdatePlayerFocus(w);
            foreach (Fighter f in w.Agents)
                if (f.Alive) Movement.UpdateMap(w, f);
            targeting.MaybeRunPass(w);
            foreach (Fighter f in w.Agents)
            {
                if (!f.Alive || f.Id == w.PinnedId || f.IsPlayer && playerInput.HasValue) continue;
                f.Stick = Movement.Drive(w, targeting, f, out string phase);
                if (f.Id < phases.Length) phases[f.Id] = phase;
            }
            Exchange.Tick(w);

            foreach (Fighter f in w.Agents)
            {
                if (!f.Alive) continue;
                if (f.Id == w.PinnedId)
                {
                    // drag-held: position is user-owned, but the facing system
                    // keeps running so camera behaviour stays observable
                    f.Vel = Vector2.Zero;
                    f.PressurePlan = default;
                    Vector2 pinnedDesired = Facing.Desired(w, targeting, f);
                    f.Face = Facing.Step(f.Face, pinnedDesired, dt);
                    f.MoveHeading = Facing.Step(f.MoveHeading, pinnedDesired, dt, 230f);
                }
                else if (f.IsPlayer && playerInput.HasValue)
                {
                    f.Vel = playerInput.Value.move;
                    if (playerInput.Value.look.LengthSquared() > 0.0001f)
                        f.Face = Facing.Step(f.Face, playerInput.Value.look, dt);
                    f.MoveHeading = f.Face;
                }
                else
                {
                    var stick = f.Stick;
                    if (stick.Length > 0.01f && !Movement.KeepsGuardCovered(w, f))
                    {
                        stick = default;
                        f.PriorityMove = false;
                        if (f.Id < phases.Length) phases[f.Id] = "spatial-hold";
                    }
                    f.Vel = Locomotion.DriveStick(f.Vel, stick, f.MoveHeading, dt);
                    Vector2 desired = Facing.Desired(w, targeting, f);
                    f.Face = Facing.Step(f.Face, desired, dt);
                    f.MoveHeading = Facing.Step(f.MoveHeading, desired, dt, f.Vel.LengthSquared() > 0.01f ? 130f : 230f);
                }
            }
            w.Integrate(dt);
            w.Now += dt;
        }

        // ------------------------------------------------------------------
        // Windowed app.
        // ------------------------------------------------------------------
        private static void Windowed(int startPerSide, string startLayout)
        {
            var w = new World();
            var targeting = new Targeting();
            var renderer = new Renderer();
            int perSide = startPerSide;
            bool obstacles = false;
            bool playerMode = false;
            bool paused = false;
            bool showGroups = false, showContact = true, showSlots = true;
            string[] layouts = { "line", "offset", "scatter", "uneven" };
            int layout = Math.Max(0, Array.IndexOf(layouts, startLayout));
            w.Layout = startLayout;
            float speed = 1f;
            float remaining = 0f;
            const float step = 1f / 60f;
            int selected = -1;

            w.Reset(perSide, obstacles);
            targeting.Reset();
            SimLog.Open();
            SimLog.Space(w, perSide, w.Layout, obstacles, playerMode);

            Raylib.InitWindow(Renderer.ScreenW, Renderer.ScreenH, "BattleBoard — CombatAI whiteboard");
            Raylib.SetTargetFPS(60);

            var phases = new string[256];
            float snapTimer = 0f;
            int dragId = -1;
            Vector2 dragOffset = Vector2.Zero;
            Vector2 dragGrabPos = Vector2.Zero;
            while (!Raylib.WindowShouldClose())
            {
                float frameTime = Math.Min(Raylib.GetFrameTime(), 0.10f);
                Vector2 mouse = Raylib.GetMousePosition();

                // ---- keys ----
                if (Raylib.IsKeyPressed(KeyboardKey.Space)) paused = !paused;
                if (Raylib.IsKeyPressed(KeyboardKey.G)) showGroups = !showGroups;
                if (Raylib.IsKeyPressed(KeyboardKey.C)) showContact = !showContact;
                if (Raylib.IsKeyPressed(KeyboardKey.F)) showSlots = !showSlots;
                if (Raylib.IsKeyPressed(KeyboardKey.L))
                {
                    layout = (layout + 1) % layouts.Length;
                    w.Layout = layouts[layout];
                    GotoReset(w, targeting, perSide, obstacles, playerMode, ref selected);
                    SimLog.Write($"[MODE] t={w.Now:F1} layout={w.Layout}");
                    SimLog.Space(w, perSide, w.Layout, obstacles, playerMode);
                }
                if (Raylib.IsKeyPressed(KeyboardKey.R))
                {
                    w.Reset(perSide, obstacles);
                    targeting.Reset();
                    selected = -1;
                    if (playerMode) PickPlayer(w);
                    SimLog.Write($"[MODE] t={w.Now:F1} reset perSide={perSide} obstacles={obstacles} playerMode={playerMode} playerId={w.PlayerId}");
                    SimLog.Space(w, perSide, w.Layout, obstacles, playerMode);
                }
                if (Raylib.IsKeyPressed(KeyboardKey.O))
                {
                    obstacles = !obstacles;
                    w.Reset(perSide, obstacles);
                    targeting.Reset();
                    selected = -1;
                    if (playerMode) PickPlayer(w);
                    SimLog.Write($"[MODE] t={w.Now:F1} obstacles={obstacles}");
                    SimLog.Space(w, perSide, w.Layout, obstacles, playerMode);
                }
                if (Raylib.IsKeyPressed(KeyboardKey.P))
                {
                    playerMode = !playerMode;
                    foreach (Fighter f in w.Agents) f.IsPlayer = false;
                    w.PlayerId = -1;
                    if (playerMode) PickPlayer(w);
                    SimLog.Write($"[MODE] t={w.Now:F1} playerMode={playerMode} playerId={w.PlayerId}");
                    SimLog.Space(w, perSide, w.Layout, obstacles, playerMode);
                }
                if (Raylib.IsKeyPressed(KeyboardKey.Equal) || Raylib.IsKeyPressed(KeyboardKey.KpAdd))
                    speed = Math.Min(4f, speed * 1.5f);
                if (Raylib.IsKeyPressed(KeyboardKey.Minus) || Raylib.IsKeyPressed(KeyboardKey.KpSubtract))
                    speed = Math.Max(0.25f, speed / 1.5f);
                if (Raylib.IsKeyPressed(KeyboardKey.One)) { perSide = 1; GotoReset(w, targeting, perSide, obstacles, playerMode, ref selected); }
                if (Raylib.IsKeyPressed(KeyboardKey.Two)) { perSide = 2; GotoReset(w, targeting, perSide, obstacles, playerMode, ref selected); }
                if (Raylib.IsKeyPressed(KeyboardKey.Five)) { perSide = 5; GotoReset(w, targeting, perSide, obstacles, playerMode, ref selected); }
                if (Raylib.IsKeyPressed(KeyboardKey.Eight)) { perSide = 8; GotoReset(w, targeting, perSide, obstacles, playerMode, ref selected); }
                if (Raylib.IsKeyPressed(KeyboardKey.Zero)) { perSide = 20; GotoReset(w, targeting, perSide, obstacles, playerMode, ref selected); }

                // ---- mouse ----
                if (Raylib.IsMouseButtonPressed(MouseButton.Left))
                {
                    if (renderer.ClearLogsClicked(mouse))
                    {
                        renderer.ShowNotice(SimLog.ClearAll());
                    }
                    else if (selected >= 0 && renderer.KillButtonClicked(mouse))
                    {
                        Kill(w, selected);
                        selected = -1;
                    }
                    else
                    {
                        Vector2 worldMouse = renderer.ToWorld(mouse);
                        int hit = PickAgent(w, worldMouse);
                        selected = hit >= 0 ? hit : -1;
                        if (hit >= 0)
                        {
                            Fighter hf = w.ById(hit);
                            dragId = hit;
                            dragOffset = hf.Pos - worldMouse;
                            dragGrabPos = hf.Pos;
                        }
                    }
                }
                // drag-and-drop: while the button is held the grabbed agent is
                // pinned to the cursor; releasing drops it and the targeting /
                // movement systems recalculate from the new positions.
                if (dragId >= 0)
                {
                    Fighter df = w.ById(dragId);
                    if (!Raylib.IsMouseButtonDown(MouseButton.Left) || df == null || !df.Alive)
                    {
                        if (df != null && df.Alive && (df.Pos - dragGrabPos).Length() > 0.25f)
                            SimLog.Write($"[DRAG] t={w.Now:F1} drop #{dragId} at ({df.Pos.X:F1},{df.Pos.Y:F1})");
                        dragId = -1;
                        w.PinnedId = -1;
                    }
                    else
                    {
                        Vector2 targetPos = renderer.ToWorld(mouse) + dragOffset;
                        df.Pos = new Vector2(Math.Clamp(targetPos.X, 0.6f, World.ArenaW - 0.6f),
                                             Math.Clamp(targetPos.Y, 0.6f, World.ArenaH - 0.6f));
                        df.Vel = Vector2.Zero;
                        w.PinnedId = dragId;
                    }
                }
                if (Raylib.IsKeyPressed(KeyboardKey.K) && selected >= 0)
                {
                    Kill(w, selected);
                    selected = -1;
                }
                // X = clear selected agent's commitment; Shift+X = wipe all
                if (Raylib.IsKeyPressed(KeyboardKey.X))
                {
                    bool all = Raylib.IsKeyDown(KeyboardKey.LeftShift) || Raylib.IsKeyDown(KeyboardKey.RightShift);
                    if (all) targeting.ClearAllCommitments(w);
                    else if (selected >= 0) targeting.ClearCommitment(w, selected);
                }

                // ---- player input ----
                (Vector2 move, Vector2 look)? playerInput = null;
                Fighter player = w.PlayerId >= 0 ? w.ById(w.PlayerId) : null;
                if (playerMode && player != null && player.Alive)
                {
                    // facing-axes input like in game: W forward along facing
                    // (toward the pointer), S backward, A/D strafe left/right
                    float fwdIn = (Raylib.IsKeyDown(KeyboardKey.W) ? 1f : 0f) - (Raylib.IsKeyDown(KeyboardKey.S) ? 1f : 0f);
                    float latIn = (Raylib.IsKeyDown(KeyboardKey.A) ? 1f : 0f) - (Raylib.IsKeyDown(KeyboardKey.D) ? 1f : 0f);
                    Vector2 worldMouse = renderer.ToWorld(mouse);
                    Vector2 look = worldMouse - player.Pos;
                    // face follows the pointer; movement is relative to that facing
                    Vector2 facingNow = look.LengthSquared() > 0.0001f ? Vector2.Normalize(look) : player.Face;
                    Vector2 move = (fwdIn != 0f || latIn != 0f)
                        ? Locomotion.FromAxesInput(facingNow, fwdIn, latIn, Fighter.MaxSpeed)
                        : Vector2.Zero;
                    playerInput = (move, look);
                }

                if (!paused) remaining += frameTime * speed;
                else remaining = Raylib.IsKeyPressed(KeyboardKey.Period) ? step : 0f;
                while (remaining >= step)
                {
                    remaining -= step;
                    StepWorld(w, targeting, playerInput, step, phases);
                    snapTimer += step;
                    if (snapTimer >= 1f)
                    {
                        snapTimer = 0f;
                        SimLog.Snapshot(w, targeting, phases);
                        if (playerMode && player != null && player.Alive)
                        {
                            float pf = MathF.Atan2(player.Face.Y, player.Face.X) * 180f / MathF.PI;
                            Vector2 pmv = playerInput.HasValue ? playerInput.Value.move : Vector2.Zero;
                            Vector2 plk = playerInput.HasValue ? playerInput.Value.look : Vector2.Zero;
                            SimLog.Write($"[PLAYER] t={w.Now:F2} #{player.Id} pos({player.Pos.X:F1},{player.Pos.Y:F1}) face={pf:F0} " +
                                $"move({pmv.X:F1},{pmv.Y:F1}) look({plk.X:F2},{plk.Y:F2})");
                        }
                        if ((int)(w.Now) % 5 == 0)
                            SimLog.Write($"[METRIC] t={w.Now:F2} {CohesionLine(w, targeting)}");
                    }
                }

                renderer.Draw(w, targeting, selected, playerMode, paused, phases, dragId, showGroups, showContact, speed, showSlots);
            }
            Raylib.CloseWindow();
            SimLog.Write(TemporarySwitchLine());
            SimLog.Close();
        }

        private static void GotoReset(World w, Targeting targeting, int perSide, bool obstacles, bool playerMode, ref int selected)
        {
            w.Reset(perSide, obstacles);
            targeting.Reset();
            selected = -1;
            if (playerMode) PickPlayer(w);
        }

        private static void PickPlayer(World w)
        {
            foreach (Fighter f in w.Agents)
                if (f.Alive && f.Team == 1)
                {
                    f.IsPlayer = true;
                    w.PlayerId = f.Id;
                    return;
                }
        }

        private static int PickAgent(World w, Vector2 worldPos)
        {
            int best = -1;
            float bestD = 1.2f;
            foreach (Fighter f in w.Agents)
            {
                if (!f.Alive) continue;
                float d = (f.Pos - worldPos).Length();
                if (d < bestD) { bestD = d; best = f.Id; }
            }
            return best;
        }

        private static void Kill(World w, int id)
        {
            Fighter f = w.ById(id);
            if (f == null) return;
            SimLog.Kill(w, id);
            f.Alive = false;
            f.Vel = Vector2.Zero;
            ManagedSuggestCommitForget(id);
            // release everyone committed to the dead fighter; the next pass re-picks
            foreach (Fighter a in w.Agents)
                if (a.Alive && a.Committed == id) a.Committed = -1;
            if (w.PlayerId == id) w.PlayerId = -1;
        }

        private static void ManagedSuggestCommitForget(int id)
            => CombatAI.ManagedSuggestCommit.Forget(id);
    }
}
