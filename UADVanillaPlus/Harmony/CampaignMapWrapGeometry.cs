using HarmonyLib;
using Il2Cpp;
using UnityEngine;

namespace UADVanillaPlus.Harmony;

// Camera centres, copied surfaces and clicks all use the same half-open interval.
// The viewport controls which neighbours to draw, never the wrap threshold.
internal readonly struct CampaignMapWrapGeometry
{
    internal float MinX { get; }
    internal float Width { get; }
    internal float MaxX => MinX + Width;

    private CampaignMapWrapGeometry(float minX, float width)
    {
        MinX = minX;
        Width = width;
    }

    internal static bool TryCreate(Bounds bounds, float mapWidth, out CampaignMapWrapGeometry geometry)
    {
        geometry = default;
        float width = bounds.size.x;
        if (!float.IsFinite(width) || width <= 0f || !float.IsFinite(bounds.min.x) || !float.IsFinite(bounds.max.x))
            return false;

        // Use the game's navigation period even if the renderer includes padding.
        if (float.IsFinite(mapWidth) && mapWidth > 0f)
            width = mapWidth;
        geometry = new CampaignMapWrapGeometry(bounds.center.x - width * 0.5f, width);
        return true;
    }

    internal float WrapX(float x)
    {
        if ((x >= MinX && x < MaxX) || Width <= 0f || !float.IsFinite(x))
            return x;

        double offset = ((double)x - MinX) % Width;
        float wrapped = (float)(MinX + (offset < 0d ? offset + Width : offset));
        return wrapped < MaxX ? wrapped : MinX;
    }
}

[HarmonyPatch(typeof(Cam), nameof(Cam.CheckCameraBorders))]
internal static class CampaignMapWrapCameraBoundsPatch
{
    [HarmonyPrefix]
    private static bool Prefix(Cam __instance)
    {
        if (CampaignMapWrapVisualPatch.CurrentMapWidth() <= 0f || !GameManager.IsWorldMap)
            return true;

        CampaignMap? map = CampaignMap.Instance;
        if (map == null || !CampaignMapWrapVisualPatch.IsActive(map) || __instance.cameraComp == null)
            return true;

        CampaignMapWrapGeometry geometry = CampaignMapWrapVisualPatch.Geometry;
        float halfHeight = __instance.cameraComp.orthographicSize;
        Transform transform = __instance.transform;
        Vector3 position = transform.position;
        if (!float.IsFinite(position.x) || !float.IsFinite(halfHeight))
            return true;

        __instance.leftBorder = geometry.MinX;
        __instance.rightBorder = geometry.MaxX;
        float limit = Mathf.Max(0f, CampaignMap.MapSize.z - halfHeight + 1f);
        __instance.topBorder = limit;
        __instance.bottomBorder = -limit;

        float x = geometry.WrapX(position.x);
        float z = Mathf.Clamp(position.z, -limit, limit);
        if (x != position.x || z != position.z)
        {
            transform.position = new Vector3(x, position.y, z);
            __instance.CampaignModePositionChanged = true;
        }

        CampaignMapWrapVisualPatch.RuntimeUpdate(__instance, map, x != position.x);
        return false;
    }
}

[HarmonyPatch(typeof(CampaignMap), nameof(CampaignMap.OnClickDetected))]
internal static class CampaignMapWrapClickNormalizePatch
{
    [HarmonyPrefix]
    private static void Prefix(CampaignMap __instance, ref Vector3 position)
    {
        // This runs before ClickOnPort, CanMove and RequestPath for both ports
        // and task forces. Native OtherSideOfMesh and route splitting need
        // the real destination, regardless of which marker copy was selected.
        if (CampaignMapWrapVisualPatch.IsActive(__instance))
            position.x = CampaignMapWrapVisualPatch.Geometry.WrapX(position.x);
    }
}
