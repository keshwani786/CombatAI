using System.Collections.Generic;

namespace CombatAI
{
    internal static class ManagedChargeTargetPlanner
    {
        internal sealed class Fighter
        {
            public int Id, Current = -1;
            public bool Held;
            public bool CurrentInMeleeFront;
            public Candidate[] Options;
        }

        internal readonly struct Candidate
        {
            public readonly int Id;
            public readonly float Grade, Distance, Front;
            public readonly bool Incoming;
            public Candidate(int id, float grade, float distance, float front, bool incoming)
            {
                Id = id;
                Grade = grade;
                Distance = distance;
                Front = front;
                Incoming = incoming;
            }
        }

        internal static float Grade(float distance, float projected, float front, bool incumbent)
        {
            float alignment = 1f + 1.5f * System.Math.Max(0f, front) * System.Math.Max(0f, front);
            float reach = distance <= 1f ? 1.35f : 1f;
            return alignment * reach * (incumbent ? 1.15f : 1f) / ((0.65f + distance) * (0.65f + projected));
        }

        internal static int[] Plan(Fighter[] fighters, Dictionary<int, int> externalClaims)
        {
            int[] picks = new int[fighters.Length];
            Candidate[][] options = new Candidate[fighters.Length][];
            for (int i = 0; i < fighters.Length; i++)
                options[i] = SortedCopy(fighters[i].Options);

            var planned = new Dictionary<int, int>(externalClaims);
            for (int i = 0; i < fighters.Length; i++)
            {
                Fighter f = fighters[i];
                picks[i] = f.Held ? f.Current : (options[i].Length == 0 ? -1 : options[i][0].Id);
                AddClaim(planned, picks[i], +1);
            }

            var actual = new Dictionary<int, int>(externalClaims);
            for (int i = 0; i < fighters.Length; i++)
                AddClaim(actual, fighters[i].Current, +1);
            var ownerByCurrent = new Dictionary<int, int>();
            for (int i = 0; i < fighters.Length; i++)
                if (fighters[i].Current >= 0 && Claims(actual, fighters[i].Current) == 1)
                    ownerByCurrent[fighters[i].Current] = i;

            bool[] coordinated = new bool[fighters.Length];
            bool[] exchanged = new bool[fighters.Length];

            // Coordinate against actual distinct incumbent pairings before the
            // independent projected choices can freeze into crossed lanes.
            for (int i = 0; i < fighters.Length; i++)
            {
                Fighter f = fighters[i];
                int current = f.Current;
                if (f.Held || coordinated[i] || current < 0 || Claims(actual, current) != 1
                    || !TryOption(options[i], current, out Candidate old)) continue;
                foreach (Candidate c in options[i])
                {
                    if (c.Id == current || c.Front < 0.40f || c.Distance > 2f || !(c.Grade >= old.Grade * 1.12f)) continue;
                    if (!ownerByCurrent.TryGetValue(c.Id, out int j) || j <= i || fighters[j].Held || coordinated[j]
                        || Claims(actual, c.Id) != 1) continue;
                    if (!TryOption(options[j], c.Id, out Candidate peerOld) || !TryOption(options[j], current, out Candidate peerNew)) continue;
                    if (peerNew.Front < 0.40f || peerNew.Distance > 2f || !(peerNew.Grade >= peerOld.Grade * 1.12f)) continue;
                    if (ThirdPartyPlanned(planned, picks, i, j, c.Id) || ThirdPartyPlanned(planned, picks, i, j, current)) continue;
                    SetPick(planned, picks, i, c.Id);
                    SetPick(planned, picks, j, current);
                    coordinated[i] = coordinated[j] = true;
                    exchanged[i] = exchanged[j] = true;
                    break;
                }
            }

            // An already active 2v1 must not evaporate because both attackers'
            // independent best choices point elsewhere. Keep exactly one on the
            // victim; prefer to release the fighter with a real incoming free peel.
            for (int i = 0; i < fighters.Length; i++)
            {
                Fighter first = fighters[i];
                int victim = first.Current;
                if (first.Held || coordinated[i] || victim < 0 || Claims(actual, victim) != 2) continue;
                int j = -1;
                int internalCount = 0;
                for (int k = 0; k < fighters.Length; k++)
                    if (fighters[k].Current == victim)
                    {
                        internalCount++;
                        if (k != i) j = k;
                    }
                if (internalCount != 2 || j < 0 || j < i || fighters[j].Held || coordinated[j]) continue;

                bool hasI = TryFindActivePeel(fighters, options, planned, actual, picks, i, j, victim, out Candidate peelI);
                bool hasJ = TryFindActivePeel(fighters, options, planned, actual, picks, j, i, victim, out Candidate peelJ);

                int stayer, peeler;
                Candidate peel = default;
                bool hasPeel = false;
                if (hasI && !hasJ)
                {
                    peeler = i; stayer = j; peel = peelI; hasPeel = true;
                }
                else if (hasJ && !hasI)
                {
                    peeler = j; stayer = i; peel = peelJ; hasPeel = true;
                }
                else
                {
                    bool firstLower = first.Id < fighters[j].Id;
                    stayer = firstLower ? i : j;
                    peeler = firstLower ? j : i;
                    if (peeler == i && hasI) { peel = peelI; hasPeel = true; }
                    if (peeler == j && hasJ) { peel = peelJ; hasPeel = true; }
                }

                SetPick(planned, picks, stayer, victim);
                if (hasPeel) SetPick(planned, picks, peeler, peel.Id);
                coordinated[i] = coordinated[j] = true;
            }

            // Projected double-ups: only a direct incoming, currently uncovered
            // threat can peel exactly one fighter. Coverage is tested in both
            // the actual incumbent world and the projected plan world.
            for (int i = 0; i < fighters.Length; i++)
            {
                Fighter f = fighters[i];
                if (f.Held || coordinated[i] || picks[i] < 0 || Claims(planned, picks[i]) != 2) continue;
                int oldPick = picks[i];
                foreach (Candidate c in options[i])
                {
                    if (c.Id != oldPick && c.Incoming && c.Front >= 0.40f && c.Distance <= 2f
                        && Claims(actual, c.Id) == 0 && Claims(planned, c.Id) == 0)
                    {
                        SetPick(planned, picks, i, c.Id);
                        break;
                    }
                }
            }
            VetoMeleeJoins(fighters, actual, planned, picks, exchanged);
            return picks;
        }

        private static void VetoMeleeJoins(Fighter[] fighters, Dictionary<int, int> actual,
            Dictionary<int, int> planned, int[] picks, bool[] exchanged)
        {
            // Evaluate a whole pass before restoring incumbents so simultaneous joins
            // cannot be decided by fighter iteration order. Restored claims can veto
            // further switches, but a veto never gets undone in this plan.
            var vetoes = new List<int>();
            do
            {
                vetoes.Clear();
                for (int i = 0; i < fighters.Length; i++)
                {
                    Fighter f = fighters[i];
                    int pick = picks[i];
                    if (exchanged[i] || !f.CurrentInMeleeFront || f.Current < 0 || pick < 0 || pick == f.Current) continue;
                    if (Claims(actual, pick) > 0 || Claims(planned, pick) > 1)
                        vetoes.Add(i);
                }
                foreach (int i in vetoes)
                    SetPick(planned, picks, i, fighters[i].Current);
            } while (vetoes.Count != 0);
        }

        private static bool TryFindActivePeel(Fighter[] fighters, Candidate[][] options,
            Dictionary<int, int> planned, Dictionary<int, int> actual, int[] picks,
            int actorIndex, int peerIndex, int victim, out Candidate found)
        {
            foreach (Candidate c in options[actorIndex])
            {
                if (c.Id == victim || !c.Incoming || c.Front < 0.40f || c.Distance > 2f
                    || Claims(actual, c.Id) != 0) continue;
                int thirdParty = Claims(planned, c.Id)
                    - (picks[actorIndex] == c.Id ? 1 : 0)
                    - (picks[peerIndex] == c.Id ? 1 : 0);
                if (thirdParty == 0)
                {
                    found = c;
                    return true;
                }
            }
            found = default;
            return false;
        }

        private static bool ThirdPartyPlanned(Dictionary<int, int> planned, int[] picks, int i, int j, int target)
        {
            int count = Claims(planned, target)
                - (picks[i] == target ? 1 : 0)
                - (picks[j] == target ? 1 : 0);
            return count != 0;
        }

        private static void SetPick(Dictionary<int, int> claims, int[] picks, int index, int target)
        {
            AddClaim(claims, picks[index], -1);
            picks[index] = target;
            AddClaim(claims, picks[index], +1);
        }

        private static Candidate[] SortedCopy(Candidate[] source)
        {
            if (source == null || source.Length == 0) return new Candidate[0];
            Candidate[] copy = (Candidate[])source.Clone();
            for (int i = 1; i < copy.Length; i++)
            {
                Candidate value = copy[i];
                int j = i - 1;
                while (j >= 0 && (copy[j].Grade < value.Grade || (copy[j].Grade == value.Grade && copy[j].Id > value.Id)))
                {
                    copy[j + 1] = copy[j];
                    j--;
                }
                copy[j + 1] = value;
            }
            return copy;
        }

        private static bool TryOption(Candidate[] options, int id, out Candidate found)
        {
            for (int i = 0; i < options.Length; i++)
                if (options[i].Id == id)
                {
                    found = options[i];
                    return true;
                }
            found = default;
            return false;
        }

        private static int Claims(Dictionary<int, int> claims, int id)
            => id >= 0 && claims.TryGetValue(id, out int count) ? count : 0;

        private static void AddClaim(Dictionary<int, int> claims, int id, int delta)
        {
            if (id < 0) return;
            int count = Claims(claims, id) + delta;
            if (count <= 0) claims.Remove(id);
            else claims[id] = count;
        }
    }
}
