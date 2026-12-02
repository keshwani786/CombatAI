using System;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace CombatAI
{
    // =======================================================================
    // TEAM PRACTICE ALLY-SPAWN BLOCK: Harmony PREFIXES on AO's internal
    // TeamPracticeController initial ally-spawn loop and SpwanAllyAgent leaf.
    // AO's Team practice fills the player's team with party companions; our
    // GroupFight spec wants the player ALONE on a neutral third team. The
    // initial loop must be skipped as a whole because its spawn counter is
    // incremented inside the leaf: skipping only the leaf there leaves the
    // counter frozen and the initial spawn loop never finishes. The shared
    // prefix still suppresses later bounded wave/respawn leaf calls. Normal
    // AO team practice is untouched. Lazily installed once via EnsureApplied()
    // from BeginPractice(GroupFight5v5). MasterStrikes pattern: no AO/Harmony
    // types on the class surface, try/catch everywhere, idempotent, never
    // throws into the game.
    // =======================================================================
    internal static class ArenaTeamPracticePatch
    {
        private static bool _attempted;

        public static void EnsureApplied()
        {
            if (_attempted)
                return;
            _attempted = true;
            try
            {
                // TeamPracticeController is internal -- locate it through the
                // loaded assembly list so the exact AO assembly name/version
                // never appears in our code.
                Type ctrl = null;
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    ctrl = asm.GetType("ArenaOverhaul.Managers.TeamPracticeController") ?? asm.GetType("ArenaOverhaul.ArenaPractice.TeamPracticeController");
                    if (ctrl != null)
                        break;
                }
                const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                MethodInfo initialSpawn = ctrl?.GetMethod("SpawnInitialPlayerTeamAgents", flags);
                MethodInfo allySpawn = ctrl?.GetMethod("SpwanAllyAgent", flags);
                if (initialSpawn == null || allySpawn == null)
                {
                    CombatAiLog.Log("[ARENA] team-practice patch NOT applied: initial or wave ally-spawn entry missing (AO internals changed?).");
                    return;
                }
                ApplyPatch(initialSpawn, allySpawn);
            }
            catch (Exception e)
            {
                CombatAiLog.Log($"[ARENA] team-practice patch NOT applied: {e.GetType().Name}: {e.Message}");
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ApplyPatch(MethodInfo initialSpawn, MethodInfo allySpawn)
        {
            bool initialPatched = false;
            try
            {
                HarmonyLib.Harmony harmony = new HarmonyLib.Harmony("combatai.arena.noallies");
                MethodInfo prefixMethod = typeof(ArenaTeamPracticePatch).GetMethod(nameof(AllySpawnPrefix),
                    BindingFlags.Static | BindingFlags.NonPublic);
                var prefix = new HarmonyLib.HarmonyMethod(prefixMethod);
                harmony.Patch(initialSpawn, prefix: prefix);
                initialPatched = true;
                harmony.Patch(allySpawn, prefix: prefix);
                CombatAiLog.Log("[ARENA] team-practice patch applied: initial and wave ally-spawn prefixes armed.");
            }
            catch (Exception e)
            {
                CombatAiLog.Log(initialPatched
                    ? $"[ARENA] team-practice wave ally-spawn prefix NOT applied: {e.GetType().Name}: {e.Message}; initial ally-spawn skip remains armed."
                    : $"[ARENA] team-practice patch NOT applied: {e.GetType().Name}: {e.Message}");
            }
        }

        // false = skip the original initial loop or wave leaf. PendingArenaFight
        // covers spawning before our arm tick; the active arena gate covers the
        // armed group fight without suppressing ordinary AO team practice.
        private static bool AllySpawnPrefix()
        {
            return CombatAiState.PendingArenaFight != CombatAiArenaKind.GroupFight5v5
                && !(CombatAiState.ArenaFightActive && CombatAiState.GroupFightMode);
        }
    }
}
