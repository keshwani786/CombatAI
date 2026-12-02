namespace CombatAI
{
    internal static class JoinSwapPolicy
    {
        internal static bool BetterMatch(float oldDistanceSquared, float newDistanceSquared)
        {
            if (!(newDistanceSquared > 0f && oldDistanceSquared < float.PositiveInfinity
                && newDistanceSquared <= oldDistanceSquared * 0.5625f)) return false;
            return (float)System.Math.Sqrt(oldDistanceSquared) - (float)System.Math.Sqrt(newDistanceSquared) >= 0.35f;
        }

        internal static bool IsReciprocal(int actor, int peer, int from, int to,
            int observedPeer, int observedFrom, int observedTo)
            => actor != peer && from >= 0 && to >= 0 && from != to
                && observedPeer == actor && observedFrom == to && observedTo == from;
    }
}
