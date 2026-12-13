using HarmonyLib;
using Muse.Goi2.Entity.Vo;
using Muse.Icarus.Coop.WorldMap;
using System;
using System.Collections.Generic;

namespace BuffKit.SimpleFixes;

/// <summary>
/// Fixes World Map issues:
/// - Lockups and NullReferenceExceptions when a territory's active conflict ends
///   (while viewing it, after spending coin to close the conflict, or on periodic refreshes).
/// - Disappearing territory faction/alliance ownership colors after switching away from and
///   back to the World Map.
/// </summary>
[HarmonyPatch]
public static class FixWorldMap
{
    private static bool IsConflictValid(WorldMapTerritory.ConflictData conflict)
    {
        return conflict != null
            && conflict.data != null
            && conflict.data.Attacker != null
            && conflict.data.Defender != null;
    }

    private static bool IsTerritoryActiveForPlayer(WorldMapTerritory territory)
    {
        return territory != null
            && territory.Faction != null
            && territory.conflicts != null
            && territory.conflicts.Count > 0
            && IsConflictValid(territory.FirstConflictRelevantToPlayer);
    }

    private static void ExitInactiveTerritoryView(UIWorldMapBattleTrackPanel panel)
    {
        if (panel == null) return;

        MuseLog.Info("Viewed world map territory is no longer active; exiting territory view.");

        if (panel.ReinforcePanelActivated)
        {
            panel.DeactivateReinforcePanel();
        }

        if (WorldMapManager.ViewedTerritory != null)
        {
            panel.StopViewingTerritory();
        }
        else
        {
            panel.Deactivate();
        }
    }

    private static void SyncAndFlagRedraw()
    {
        var territories = WorldMapManager.Territories;
        if (territories != null)
        {
            for (var i = 0; i < territories.Length; i++)
            {
                var territory = territories[i];
                if (territory != null && territory.image != null && territory.Faction != null)
                {
                    if (territory.image.color != territory.Faction.territoryColor)
                    {
                        territory.image.color = territory.Faction.territoryColor;
                    }
                }
            }
        }

        WorldMapTerritoryRenderer.FlagForRedraw();
    }

    [HarmonyPatch(typeof(WorldMapManager), nameof(WorldMapManager.ShowMap))]
    [HarmonyPostfix]
    private static void ShowMap_Postfix()
    {
        if (WorldMapManager.instance != null && WorldMapManager.instance.latestRefreshTerritoryIndex != 0)
        {
            SyncAndFlagRedraw();
        }
    }

    [HarmonyPatch(typeof(WorldMapManager), nameof(WorldMapManager.ProcessTerritoryConflictData))]
    [HarmonyPrefix]
    private static bool ProcessTerritoryConflictData_Prefix(WorldMapTerritory targetTerritory, LocationEncounterVO encounter)
    {
        if (targetTerritory == null) return false;

        if (encounter == null || encounter.Attacker == null || encounter.Defender == null)
        {
            targetTerritory.conflicts?.Clear();
            return false;
        }

        return true;
    }

    [HarmonyPatch(typeof(UIWorldMapBattleTrackPanel), nameof(UIWorldMapBattleTrackPanel.ApplyTerritoryData))]
    [HarmonyPrefix]
    private static bool ApplyTerritoryData_Prefix(UIWorldMapBattleTrackPanel __instance, WorldMapTerritory territory)
    {
        if (!WorldMapManager.MapIsActive) return true;

        if (!IsTerritoryActiveForPlayer(territory))
        {
            ExitInactiveTerritoryView(__instance);
            return false;
        }

        return true;
    }

    [HarmonyPatch(typeof(UIWorldMapBattleTrackPanel), nameof(UIWorldMapBattleTrackPanel.ApplyDataToProgressTracks))]
    [HarmonyPrefix]
    private static bool ApplyDataToProgressTracks_Prefix(UIWorldMapBattleTrackPanel __instance, WorldMapTerritory territory)
    {
        if (!IsTerritoryActiveForPlayer(territory))
        {
            ExitInactiveTerritoryView(__instance);
            return false;
        }

        return true;
    }

    [HarmonyPatch(typeof(UIWorldMapTerritoryMarker), nameof(UIWorldMapTerritoryMarker.OnMarkerClicked))]
    [HarmonyPrefix]
    private static bool OnMarkerClicked_Prefix(UIWorldMapTerritoryMarker __instance)
    {
        return IsTerritoryActiveForPlayer(__instance.associatedTerritory);
    }

    [HarmonyPatch(typeof(UIWorldMapTerritoryMarker), nameof(UIWorldMapTerritoryMarker.UpdateForTerritory))]
    [HarmonyPrefix]
    private static bool UpdateForTerritory_Prefix(
        UIWorldMapTerritoryMarker __instance,
        WorldMapTerritory territory,
        WorldMapTerritory.ConflictData conflict)
    {
        if (territory == null || territory.Faction == null || !IsConflictValid(conflict))
        {
            __instance.gameObject.SetActive(false);
            return false;
        }

        var factions = WorldMapFactionManager.Factions;
        var attackerId = conflict.AttackerID;
        if (factions == null || attackerId < 0 || attackerId >= factions.Length || factions[attackerId] == null)
        {
            __instance.gameObject.SetActive(false);
            return false;
        }

        return true;
    }

    [HarmonyPatch(typeof(UIWorldMapBattlePanel), nameof(UIWorldMapBattlePanel.UpdateMarkers), new Type[0])]
    [HarmonyPrefix]
    private static bool UpdateMarkers_Prefix()
    {
        if (NetworkedPlayer.Local == null
            || NetworkedPlayer.Local.MyFaction == null
            || WorldMapFactionManager.CurrentPlayerFaction == null)
        {
            return false;
        }

        var territories = WorldMapManager.Territories;
        if (territories != null)
        {
            for (var i = 0; i < territories.Length; i++)
            {
                var territory = territories[i];
                if (territory == null || territory.conflicts == null) continue;

                for (var j = territory.conflicts.Count - 1; j >= 0; j--)
                {
                    if (!IsConflictValid(territory.conflicts[j]))
                    {
                        territory.conflicts.RemoveAt(j);
                    }
                }
            }
        }

        return true;
    }

    [HarmonyPatch(typeof(UIWorldMapReinforcePanel), nameof(UIWorldMapReinforcePanel.TerritoryItemBoughtResponse))]
    [HarmonyPrefix]
    private static bool TerritoryItemBoughtResponse_Prefix(
        UIWorldMapReinforcePanel __instance,
        bool success,
        UserWorldInfoVO userData,
        LocationEncounterVO updatedConflict,
        IList<WorldItemLogVO> updatedLogs)
    {
        if (!success) return true;

        var conflictClosed = updatedConflict == null
            || updatedConflict.Attacker == null
            || updatedConflict.Defender == null;

        if (WorldMapManager.ViewedTerritory == null || conflictClosed || updatedLogs == null)
        {
            if (userData != null)
            {
                WorldMapManager.ProcessQueryData(userData, null, null);
            }

            if (WorldMapManager.ViewedTerritory != null)
            {
                if (updatedLogs != null)
                {
                    WorldMapManager.ViewedTerritory.cachedWorldItemLogs = new List<WorldItemLogVO>(updatedLogs);
                }

                if (conflictClosed)
                {
                    WorldMapManager.ViewedTerritory.conflicts?.Clear();
                }
            }

            __instance.ItemBoughtResponse(success, userData);

            if (conflictClosed)
            {
                WorldMapManager.ViewedTerritory = null;
                WorldMapManager.GetTerritoryData();
                WorldMapManager.RequestFactionConflictData();
            }

            return false;
        }

        return true;
    }
}
