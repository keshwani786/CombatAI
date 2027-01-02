using System;
using System.IO;
using System.Numerics;

namespace BattleBoard
{
    // File log for post-run analysis: one file per session in ./logs.
    // Lines are tagged like the mod's combat log so the same reading habits
    // apply: [PASS] targeting passes, [PICK] per-fighter decisions with the
    // production rule that fired, [SNAP] periodic full positions/facing,
    // [KILL] removals, [METRIC] cohesion/facing numbers.
    internal static class SimLog
    {
        private static StreamWriter _w;
        public static string Path { get; private set; } = "";

        public static void Open()
        {
            if (_w != null) return;
            string dir = System.IO.Path.Combine(AppContext.BaseDirectory, "logs");
            Directory.CreateDirectory(dir);
            Path = System.IO.Path.Combine(dir, "battleboard_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".log");
            _w = new StreamWriter(Path, append: false) { AutoFlush = true };
            Write($"session start {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        }

        public static void Write(string line)
        {
            _w?.WriteLine(line);
        }

        // Delete every log in the session folder and start a fresh file.
        // Returns what happened so the window can say so.
        public static string ClearAll()
        {
            string dir = System.IO.Path.GetDirectoryName(Path);
            if (_w != null) { _w.Dispose(); _w = null; }
            int deleted = 0, kept = 0;
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                foreach (string file in Directory.GetFiles(dir, "*.log"))
                    try { File.Delete(file); deleted++; }
                    catch (Exception) { kept++; }   // in use by another window
            Path = "";
            Open();
            Write("logs cleared by user");
            return $"Deleted {deleted} log file(s)" + (kept > 0 ? $", {kept} in use" : "") + " - new log started";
        }

        public static void Close()
        {
            if (_w == null) return;
            Write("session end");
            _w.Dispose();
            _w = null;
        }

        // Space of the session: arena, obstacles and every starting position.
        public static void Space(World w, int perSide, string layout, bool obstacles, bool playerMode)
        {
            Write($"[SPACE] t={w.Now:F2} arena={World.ArenaW:F1}x{World.ArenaH:F1} perSide={perSide} layout={layout} " +
                $"obstacles={(obstacles ? w.Obstacles.Count : 0)} playerMode={playerMode} player=#{w.PlayerId}");
            foreach (Obstacle o in w.Obstacles)
                Write($"[SPACE]   wall x={o.Left:F1}..{o.Right:F1} y={o.Bottom:F1}..{o.Top:F1}");
            foreach (Fighter a in w.Agents)
            {
                float faceDeg = MathF.Atan2(a.Face.Y, a.Face.X) * 180f / MathF.PI;
                Write($"[SPACE]   #{a.Id} t{a.Team}{(a.IsPlayer ? " PLAYER" : "")} pos({a.Pos.X:F1},{a.Pos.Y:F1}) face={faceDeg:F0}");
            }
        }

        // Periodic full snapshot: every live agent's position, facing (actual
        // and desired), step, line slot, commitment, movement phase and frame.
        public static void Snapshot(World w, Targeting targeting, string[] phases)
        {
            if (_w == null) return;
            Write($"[SNAP] t={w.Now:F2} player=#{w.PlayerId}");
            foreach (Fighter a in w.Agents)
            {
                if (!a.Alive) continue;
                string phase = a.Id < phases.Length ? phases[a.Id] : "?";
                float faceDeg = MathF.Atan2(a.Face.Y, a.Face.X) * 180f / MathF.PI;
                Vector2 want = Facing.Desired(w, targeting, a);
                float wantDeg = want.LengthSquared() > 0.0001f ? MathF.Atan2(want.Y, want.X) * 180f / MathF.PI : faceDeg;
                float wantErr = Math.Abs(Norm180(wantDeg - faceDeg));
                string victim = "";
                if (a.Committed >= 0 && w.ById(a.Committed) is Fighter vt && vt.Alive)
                {
                    Vector2 bearing = vt.Pos - a.Pos;
                    float bearDeg = MathF.Atan2(bearing.Y, bearing.X) * 180f / MathF.PI;
                    float err = Math.Abs(Norm180(bearDeg - faceDeg));
                    victim = $" victim=#{a.Committed} dist={bearing.Length():F2} faceErr={err:F0}";
                }
                string station = "";
                if (targeting.GroupOrders.TryGetOrder(a.Id, out var order) && order.Station.Active)
                {
                    var st = order.Station;
                    float slotErr = MathF.Sqrt((st.Slot.X - a.Pos.X) * (st.Slot.X - a.Pos.X)
                        + (st.Slot.Y - a.Pos.Y) * (st.Slot.Y - a.Pos.Y));
                    station = $" slot({st.Slot.X:F1},{st.Slot.Y:F1}) mode={st.Mode} slotErr={slotErr:F2}";
                }
                string frame = "";
                if (targeting.Frontline.Frames.TryGetValue(a.Id, out CombatAI.ManagedGroupTactics.Frame fr))
                    frame = $" line[g={fr.Core} n={fr.Members} contact={(fr.Contact ? 1 : 0)} rejoin={(fr.Rejoining ? 1 : 0)} form={(fr.InFormation ? 1 : 0)} ally={fr.NearestAlly:F1}]";
                Write($"[SNAP]   #{a.Id} t{a.Team}{(a.IsPlayer ? " PLAYER" : "")} pos({a.Pos.X:F1},{a.Pos.Y:F1}) face={faceDeg:F0} " +
                    $"want={wantDeg:F0} wantErr={wantErr:F0} vel({a.Vel.X:F1},{a.Vel.Y:F1}) " +
                    $"step({a.Stick.X:F2},{a.Stick.Y:F2}) goal={a.MoveGoalDistance:F2} " +
                    $"phase={phase} combat={a.Combat.Phase}{victim}{station}{frame}");
            }
        }

        public static void Kill(World w, int id)
            => Write($"[KILL] t={w.Now:F2} #{id}");

        private static float Norm180(float deg)
        {
            while (deg > 180f) deg -= 360f;
            while (deg < -180f) deg += 360f;
            return deg;
        }
    }
}
