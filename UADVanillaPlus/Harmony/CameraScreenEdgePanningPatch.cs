using System;
using Il2Cpp;
using HarmonyLib;
using MelonLoader;
using UADVanillaPlus.GameData;
using UnityEngine;

namespace UADVanillaPlus.Harmony;

[HarmonyPatch(typeof(CameraController), "CheckScreenScroll")]
internal static class BattleCameraControllerScreenEdgePanningPatch
{
    [HarmonyPrepare]
    private static bool Prepare()
    {
        bool targetFound = AccessTools.Method(typeof(CameraController), "CheckScreenScroll", Type.EmptyTypes) != null;
        Melon<UADVanillaPlusMod>.Logger.Msg(
            $"UADVP screen edge panning proof: CameraController.CheckScreenScroll target={(targetFound ? "yes" : "no")}.");
        return targetFound;
    }

    [HarmonyPrefix]
    private static bool Prefix()
        => ModSettings.ScreenEdgePanningEnabled;
}

[HarmonyPatch(typeof(Cam), nameof(Cam.Update))]
internal static class CamScreenEdgePanningUpdatePatch
{
    [HarmonyPrepare]
    private static bool Prepare()
    {
        bool targetFound = AccessTools.Method(typeof(Cam), nameof(Cam.Update), Type.EmptyTypes) != null;
        Melon<UADVanillaPlusMod>.Logger.Msg(
            $"UADVP screen edge panning proof: Cam.Update campaign/battle edge suppression target={(targetFound ? "yes" : "no")}.");
        return targetFound;
    }

    private struct ScrollState
    {
        internal bool Active;
        internal bool Campaign;
        internal float PreviousValue;
        internal Vector3 Position;
        internal float OrthoSize;
        internal float Width;
        internal float Height;
    }

    [HarmonyPrefix]
    private static void Prefix(Cam __instance, out ScrollState __state)
    {
        __state = default;
        if (ModSettings.ScreenEdgePanningEnabled || __instance == null)
            return;

        if (GameManager.IsCampaign && GameManager.IsWorldMap)
        {
            // The campaign edge branch uses scrollSensitivity. Zoom, dragging
            // and keyboard motion have their own multipliers in Cam.Update.
            __state.Campaign = true;
            __state.Position = __instance.transform.position;
            __state.OrthoSize = __instance.CampaignMapPrevOrthoSize;
            __state.Width = __instance.width;
            __state.Height = __instance.height;
            __state.PreviousValue = __instance.scrollSensitivity;
            __state.Active = true;
            __instance.scrollSensitivity = 0f;
        }
        else
        {
            __state.PreviousValue = __instance.borderScrollSize;
            __state.Active = true;
            __instance.borderScrollSize = -1f;
        }
    }

    [HarmonyFinalizer]
    private static void Finalizer(Cam __instance, ScrollState __state)
    {
        if (!__state.Active || __instance == null)
            return;

        if (!__state.Campaign)
        {
            __instance.borderScrollSize = __state.PreviousValue;
            return;
        }

        __instance.scrollSensitivity = __state.PreviousValue;
        // Vanilla still marks an edge frame dirty for a zero delta. Keep real
        // camera and viewport changes. MapUI.ForceRefresh remains independent.
        if (__instance.CampaignModePositionChanged &&
            __instance.CampaignMapPrevOrthoSize == __state.OrthoSize &&
            __instance.width == __state.Width && __instance.height == __state.Height &&
            __instance.transform.position.Equals(__state.Position))
        {
            __instance.CampaignModePositionChanged = false;
        }
    }
}
