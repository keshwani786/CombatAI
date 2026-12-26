using System;
using System.Collections.Generic;
using System.Numerics;

namespace BattleBoard
{
    // Headless formation-quality counters, sampled after first contact.
    internal sealed class Metrics
    {
        private int _engaged, _abreast, _exposed, _outnumbered, _between, _farChase, _committed, _alive, _lone, _samples;
        private float _angleSum;
        private int _shove, _moving;
        private int _inReach, _canFight, _near;
        private int _angleN;

        public void Sample(World w)
        {
            _samples++;
            var pairs = new List<(Fighter a, Fighter b)>();
            foreach (Fighter a in w.Agents)
                if (a.Alive && a.Committed >= 0 && w.ById(a.Committed) is Fighter b && b.Alive
                    && (b.Pos - a.Pos).Length() <= Fighter.Reach + 0.3f) pairs.Add((a, b));
            foreach (Fighter a in w.Agents)
            {
                if (!a.Alive) continue;
                _alive++;
                if (a.Vel.LengthSquared() > 0.09f)
                {
                    _moving++;
                    Vector2 heading = Vector2.Normalize(a.Vel);
                    foreach (Fighter o in w.Agents)
                        if (o.Alive && o != a && o.Team == a.Team && (o.Pos - a.Pos).Length() < 0.78f
                            && Vector2.Dot(heading, Vector2.Normalize(o.Pos - a.Pos + new Vector2(0.001f, 0f))) > 0.5f)
                        { _shove++; break; }
                }
                Fighter nearest = null;
                bool behind = false;
                float best = float.MaxValue;
                int foes = 0, friends = 0;
                bool mate = false;
                foreach (Fighter o in w.Agents)
                {
                    if (!o.Alive || o == a) continue;
                    float d = (o.Pos - a.Pos).Length();
                    if (o.Team == a.Team)
                    {
                        if (d <= 2.2f) friends++;
                        if (d <= 3f) mate = true;
                        continue;
                    }
                    if (d <= 2.2f) foes++;
                    if (d < best) { best = d; nearest = o; }
                    if (d <= 2f * Fighter.Reach && Vector2.Dot(a.Face, (o.Pos - a.Pos) / Math.Max(d, 0.01f)) < -0.17f) behind = true;
                }
                if (!mate) _lone++;
                if (best <= 6f) { _near++; if (best <= Fighter.Reach) _canFight++; }
                if (a.Committed >= 0 && w.ById(a.Committed) is Fighter t && t.Alive)
                {
                    _committed++;
                    if ((t.Pos - a.Pos).Length() > 4f) _farChase++;
                    if ((t.Pos - a.Pos).Length() <= Fighter.Reach) _inReach++;
                }
                foreach (var p in pairs)
                {
                    if (p.a == a || p.b == a) continue;
                    Vector2 axis = p.b.Pos - p.a.Pos;
                    float u = Vector2.Dot(a.Pos - p.a.Pos, axis) / Math.Max(axis.LengthSquared(), 0.01f);
                    if (u > 0.2f && u < 0.8f && (a.Pos - p.a.Pos - axis * u).Length() < 0.45f) { _between++; break; }
                }
                if (nearest == null || best > 3f) continue;
                _engaged++;
                if (behind) _exposed++;
                if (foes > friends + 1) _outnumbered++;
                // local forward = bearing to the nearest enemy
                Vector2 fwd = (nearest.Pos - a.Pos) / Math.Max(best, 0.01f), lat = new Vector2(-fwd.Y, fwd.X);
                bool beside = false;
                Fighter neighbour = null;
                float nd = 3f;
                foreach (Fighter o in w.Agents)
                {
                    if (!o.Alive || o == a || o.Team != a.Team) continue;
                    Vector2 d = o.Pos - a.Pos;
                    float side = Math.Abs(Vector2.Dot(d, lat)), depth = Math.Abs(Vector2.Dot(d, fwd));
                    if (side >= 0.6f && side <= 2.0f && depth <= 0.8f) beside = true;
                    if (d.Length() < nd) { nd = d.Length(); neighbour = o; }
                }
                if (beside) _abreast++;
                if (neighbour != null)
                {
                    Vector2 d = neighbour.Pos - a.Pos;
                    _angleSum += MathF.Atan2(Math.Abs(Vector2.Dot(d, fwd)), Math.Abs(Vector2.Dot(d, lat))) * 180f / MathF.PI;
                    _angleN++;
                }
            }
        }

        private static string Pct(int n, int of) => of == 0 ? "-" : $"{100f * n / of:F0}%";

        public override string ToString()
            => $"FORMATION abreast={Pct(_abreast, _engaged)} neighbourAngle={(_angleN == 0 ? 0 : _angleSum / _angleN):F0}deg " +
               $"exposedBack={Pct(_exposed, _engaged)} outnumbered={Pct(_outnumbered, _engaged)} " +
               $"inEnemyPair={Pct(_between, _alive)} farChase={Pct(_farChase, _committed)} lone={Pct(_lone, _alive)} shoving={Pct(_shove, _moving)} inReach={Pct(_inReach, _committed)} canFight={Pct(_canFight, _near)} samples={_samples}";
    }
}
