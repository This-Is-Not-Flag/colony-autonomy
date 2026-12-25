// Clean-room, read-only RimWorld 1.7 mod skeleton for CA-002 Port17 ModPrep smoke testing.
// Zero Harmony patches, zero gameplay mutations, zero AI planning, zero custom save data.

using System;
using Verse;

namespace ColonyAutonomy.SmokeTest
{
    /// <summary>
    /// Minimal <see cref="Mod"/> entry point verifying RimWorld 1.7 assembly discovery and
    /// Port17 ModPrep v14 loading without altering any gameplay behavior.
    /// </summary>
    public sealed class SmokeTestMod : Mod
    {
        public const string ModVersion = "0.1.0";

        public SmokeTestMod(ModContentPack content) : base(content)
        {
            string rimworldVersion = "unknown";
            try
            {
                rimworldVersion = VersionControl.CurrentVersionString ?? "unknown";
            }
            catch (Exception)
            {
                // Keep startup diagnostic non-fatal if version metadata is unavailable early.
            }

            Log.Message(
                $"[CA-SmokeTest] loaded version={ModVersion} runtime={Environment.Version} rimworld={rimworldVersion}"
            );
        }
    }

    /// <summary>
    /// Minimal read-only <see cref="GameComponent"/> verifying save/load lifecycle hooks cleanly.
    /// Intentionally writes zero custom fields in <see cref="ExposeData"/> so removing the smoke
    /// test mod leaves save files untouched.
    /// </summary>
    public sealed class SmokeTestGameComponent : GameComponent
    {
        public SmokeTestGameComponent(Game game)
        {
            // No-op constructor required by Verse.GameComponent instantiation.
        }

        public override void FinalizeInit()
        {
            base.FinalizeInit();
            Log.Message($"[CA-SmokeTest] game_finalize_init program={Current.ProgramState}");
            TryLogBoundedMapPawnTaxonomy();
        }

        private static void TryLogBoundedMapPawnTaxonomy()
        {
            const int MaxInspectedPawns = 4096;
            try
            {
                Map? map = Find.CurrentMap;
                if (map?.mapPawns?.AllPawnsSpawned == null)
                {
                    return;
                }

                var spawned = map.mapPawns.AllPawnsSpawned;
                int allCount = map.mapPawns.AllPawnsSpawnedCount;
                int colonistCount = map.mapPawns.FreeColonistsSpawnedCount;
                if (spawned.Count > MaxInspectedPawns)
                {
                    Log.Message(
                        $"[CA-SmokeTest] map_pawns_overflow all={allCount} colonists={colonistCount} cap={MaxInspectedPawns}"
                    );
                    return;
                }

                int animalCount = 0;
                for (int i = 0; i < spawned.Count; i++)
                {
                    Pawn? pawn = spawned[i];
                    if (pawn?.RaceProps != null && pawn.RaceProps.Animal)
                    {
                        animalCount++;
                    }
                }

                Log.Message(
                    $"[CA-SmokeTest] map_pawns all={allCount} colonists={colonistCount} animals={animalCount}"
                );
            }
            catch (Exception)
            {
                // Keep smoke diagnostic strictly read-only and non-fatal across map transitions.
            }
        }

        public override void ExposeData()
        {
            base.ExposeData();
            // Intentionally read-only / no custom Scribe fields in CA-002 smoke test.
        }
    }
}
