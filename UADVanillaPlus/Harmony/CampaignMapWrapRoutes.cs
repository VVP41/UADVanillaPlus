using HarmonyLib;
using Il2Cpp;
using MelonLoader;
using UnityEngine;
using static UADVanillaPlus.Harmony.CampaignMapWrapVisualPatch;

namespace UADVanillaPlus.Harmony;

// GetRoute creates a route, but RefreshMovingGroups can also rewrite a
// pooled route in place. Coalesce both events until vanilla finishes sizing
// the two line renderers and destination in LateUpdate.
[HarmonyPatch(typeof(MapUI))]
internal static class CampaignMapWrapRoutes
{
    private static readonly Dictionary<IntPtr, RouteCopySet> Copies = new();
    private static readonly List<IntPtr> Removed = new();
    private static bool LeftVisible;
    private static bool RightVisible;
    private static bool GeometryDirty;
    private static float LastZoom = float.NaN;
    private static int Revision;
    private static int JoinSamples;

    internal static void SetVisibility(bool left, bool right)
    {
        LeftVisible = left;
        RightVisible = right;
        foreach (RouteCopySet pair in Copies.Values)
        {
            if (!left && !right)
                RestoreJoin(pair);
            if (!left && pair.Negative != null)
                SetActiveIfChanged(pair.Negative.gameObject, false);
            if (!right && pair.Positive != null)
                SetActiveIfChanged(pair.Positive.gameObject, false);
        }
        GeometryDirty = left || right;
    }

    [HarmonyPostfix]
    [HarmonyPatch(nameof(MapUI.GetRoute))]
    private static void AfterGetRoute() => MarkDirty();

    [HarmonyPostfix]
    [HarmonyPatch(nameof(MapUI.OnShipsGroupRemoved))]
    private static void AfterRemoval() => MarkDirty();

    [HarmonyPostfix]
    [HarmonyPatch(nameof(MapUI.RefreshMovingGroups))]
    private static void MarkDirty()
    {
        if (LeftVisible || RightVisible)
            GeometryDirty = true;
    }

    [HarmonyPostfix]
    [HarmonyPatch(nameof(MapUI.LateUpdate))]
    private static void AfterLateUpdate(MapUI __instance)
    {
        if ((!LeftVisible && !RightVisible) || (!GeometryDirty && Copies.Count == 0))
            return;

        Cam? cam = Cam.Instance;
        float zoom = cam == null ? 0f : cam.CampaignMapFovPercents;

        CampaignMap? map = CampaignMap.Instance;
        if (map == null || !IsActive(map) || map.UIMap != __instance)
            return;

        if (GeometryDirty)
        {
            var routes = __instance.routes;
            if (routes == null)
                return;

            GeometryDirty = false;
            Revision++;
            for (int i = 0, count = routes.Count; i < count; i++)
            {
                Route source = routes[i];
                if (source == null || source.Pointer == IntPtr.Zero)
                    continue;

                RouteCopySet? pair = GetOrCreateRouteCopies(source);
                if (pair == null)
                    continue;

                pair.Revision = Revision;
                SyncPair(pair, source.gameObject.activeSelf);
            }
            RemoveOldCopies();
        }
        else
        {
            foreach (RouteCopySet pair in Copies.Values)
            {
                if (pair.Source == null || pair.Negative == null || pair.Positive == null)
                {
                    GeometryDirty = true;
                    continue;
                }

                // Hover on either the original or a proxy toggles the native
                // route without calling RefreshMovingGroups.
                bool active = pair.Source.gameObject.activeSelf;
                if (active != pair.Active)
                {
                    SyncPair(pair, active);
                }
                else if (active && zoom != LastZoom)
                {
                    if (LeftVisible)
                        SyncZoom(pair.Source, pair.Negative);
                    if (RightVisible)
                        SyncZoom(pair.Source, pair.Positive);
                }
            }
        }

        LastZoom = zoom;
    }

    private static void SyncZoom(Route source, Route copy)
    {
        if (source.RouteLine != null && copy.RouteLine != null)
            copy.RouteLine.widthMultiplier = source.RouteLine.widthMultiplier;
        if (source.AdditionalLine != null && copy.AdditionalLine != null)
            copy.AdditionalLine.widthMultiplier = source.AdditionalLine.widthMultiplier;
        if (source.Destination != null && copy.Destination != null)
            copy.Destination.transform.localScale = source.Destination.transform.localScale;
    }

    private static void RemoveOldCopies()
    {
        foreach (var entry in Copies)
            if (entry.Value.Revision != Revision)
                Removed.Add(entry.Key);

        foreach (IntPtr key in Removed)
        {
            DestroyRouteCopySet(Copies[key]);
            Copies.Remove(key);
        }
        Removed.Clear();
    }

    internal static void Clear()
    {
        foreach (RouteCopySet pair in Copies.Values)
            DestroyRouteCopySet(pair);
        Copies.Clear();
        Removed.Clear();
        LeftVisible = RightVisible = GeometryDirty = false;
        LastZoom = float.NaN;
        Revision = 0;
        JoinSamples = 0;
    }

    private static void DestroyRouteCopySet(RouteCopySet pair)
    {
        RestoreJoin(pair);
        if (pair.Negative != null)
            DestroyCopy(pair.Negative.gameObject);
        if (pair.Positive != null)
            DestroyCopy(pair.Positive.gameObject);
    }

    private static RouteCopySet? GetOrCreateRouteCopies(Route source)
    {
        IntPtr key = source.Pointer;
        if (Copies.TryGetValue(key, out RouteCopySet? existing) &&
            existing.Source != null &&
            existing.Negative != null &&
            existing.Positive != null)
        {
            return existing;
        }

        if (existing != null)
        {
            Copies.Remove(key);
            DestroyRouteCopySet(existing);
        }

        Route? negative = CreateRouteCopy(source, "NegativeX");
        Route? positive = CreateRouteCopy(source, "PositiveX");
        if (negative == null || positive == null)
        {
            if (negative != null)
                UnityEngine.Object.Destroy(negative.gameObject);
            if (positive != null)
                UnityEngine.Object.Destroy(positive.gameObject);
            return null;
        }

        RouteCopySet created = new(source, negative, positive);
        Copies[key] = created;
        return created;
    }

    private static Route? CreateRouteCopy(Route source, string sideName)
    {
        if (source?.gameObject == null || source.transform.parent == null)
            return null;

        GameObject copyObject = UnityEngine.Object.Instantiate(source.gameObject, source.transform.parent);
        copyObject.SetActive(false);
        copyObject.name = $"UADVP_WrapRoute_{sideName}_{source.gameObject.name}";
        DisableColliders(copyObject);
        Route? copy = copyObject.GetComponent<Route>();
        if (copy == null)
        {
            UnityEngine.Object.Destroy(copyObject);
            return null;
        }

        return copy;
    }

    private static void SyncPair(RouteCopySet pair, bool active)
    {
        pair.Active = active;
        RestoreJoin(pair);
        if (active)
            AlignSeam(pair);

        if (LeftVisible)
            SyncRouteCopy(pair.Source, pair.Negative, -CurrentMapWidth());
        if (RightVisible)
            SyncRouteCopy(pair.Source, pair.Positive, CurrentMapWidth());
    }

    private static void SyncRouteCopy(Route source, Route copy, float xOffset)
    {
        if (source == null || copy == null)
            return;

        if (!source.gameObject.activeSelf)
        {
            SetActiveIfChanged(copy.gameObject, false);
            return;
        }

        SetActiveIfChanged(copy.gameObject, true);
        copy.transform.localRotation = source.transform.localRotation;
        copy.transform.localScale = source.transform.localScale;

        Vector3 sourcePosition = source.transform.position;
        sourcePosition.x += xOffset;
        copy.transform.position = sourcePosition;

        SyncLineRenderer(source.RouteLine, copy.RouteLine, xOffset);
        SyncLineRenderer(source.AdditionalLine, copy.AdditionalLine, xOffset);
        SyncRouteDestination(source, copy, xOffset);
    }

    // Pathfinding.Find inserts two edge points with different Z values.
    // MapUI splits there. Intersect the segment between their real neighbours
    // with the seam once, before mirroring either side. Only LineRenderer
    // vertices change. The game keeps its original path and movement data.
    private static void AlignSeam(RouteCopySet pair)
    {
        Route source = pair.Source;
        LineRenderer first = source.RouteLine;
        LineRenderer second = source.AdditionalLine;
        if (first == null || second == null || !first.useWorldSpace || !second.useWorldSpace ||
            !first.enabled || !second.enabled || !second.gameObject.activeSelf)
            return;

        int last = first.positionCount - 1;
        int count = second.positionCount;
        if (last < 1 || count < 2)
            return;

        Vector3 end = first.GetPosition(last);
        Vector3 start = second.GetPosition(0);
        bool east = end.x > start.x;
        float edge = east ? Geometry.MaxX : Geometry.MinX;
        float opposite = east ? Geometry.MinX : Geometry.MaxX;
        // Tolerance applies only to longitude. A diagonal crossing can
        // legitimately have a large latitude difference at the split.
        const float edgeTolerance = 0.5f;
        if (!(Mathf.Abs(end.x - edge) <= edgeTolerance && Mathf.Abs(start.x - opposite) <= edgeTolerance))
            return;

        Vector3 before = first.GetPosition(last - 1);
        Vector3 after = second.GetPosition(1);
        float sign = east ? 1f : -1f;
        float distanceToEdge = (edge - before.x) * sign;
        float distanceFromEdge = (after.x - opposite) * sign;
        float span = distanceToEdge + distanceFromEdge;
        if (!(distanceToEdge >= 0f && distanceFromEdge >= 0f && span > 0.0001f && span <= Geometry.Width * 0.5f))
            return;

        float z = before.z + (after.z - before.z) * (distanceToEdge / span);
        if (!float.IsFinite(z))
            return;

        Vector3 joinedEnd = new(edge, end.y, z);
        Vector3 joinedStart = new(opposite, start.y, z);
        pair.Join = new SeamJoin(last, count, end, start, joinedEnd, joinedStart);
        first.SetPosition(last, joinedEnd);
        second.SetPosition(0, joinedStart);

        if (JoinSamples < 4)
        {
            JoinSamples++;
            Melon<UADVanillaPlusMod>.Logger.Msg(
                $"UADVP map wrap: route seam x={edge:0.###}, original gap={Mathf.Abs(end.z - start.z):0.####}, joined z={z:0.####}.");
        }
    }

    // A pooled route may have been redrawn in place. Never restore saved
    // endpoints over a new route, even if the new vertex counts match.
    private static void RestoreJoin(RouteCopySet pair)
    {
        if (pair.Join is not SeamJoin join)
            return;

        pair.Join = null;
        if (pair.Source == null)
            return;

        LineRenderer first = pair.Source.RouteLine;
        LineRenderer second = pair.Source.AdditionalLine;
        if (first == null || second == null || first.positionCount != join.Last + 1 ||
            second.positionCount != join.Count || !first.GetPosition(join.Last).Equals(join.JoinedEnd) ||
            !second.GetPosition(0).Equals(join.JoinedStart))
            return;

        first.SetPosition(join.Last, join.End);
        second.SetPosition(0, join.Start);
    }

    private readonly record struct SeamJoin(int Last, int Count, Vector3 End, Vector3 Start,
        Vector3 JoinedEnd, Vector3 JoinedStart);

    private static void SyncLineRenderer(LineRenderer source, LineRenderer copy, float xOffset)
    {
        if (source == null || copy == null)
            return;

        copy.widthMultiplier = source.widthMultiplier;
        copy.enabled = source.enabled;
        bool worldSpace = source.useWorldSpace;
        int count = source.positionCount;
        copy.useWorldSpace = worldSpace;
        copy.positionCount = count;
        copy.sharedMaterial = source.sharedMaterial;
        SetActiveIfChanged(copy.gameObject, source.gameObject.activeSelf);

        for (int i = 0; i < count; i++)
        {
            Vector3 position = source.GetPosition(i);
            if (worldSpace)
                position.x += xOffset;
            copy.SetPosition(i, position);
        }
    }

    private static void SyncRouteDestination(Route source, Route copy, float xOffset)
    {
        if (source.Destination == null || copy.Destination == null)
            return;

        SetActiveIfChanged(copy.Destination, source.Destination.activeSelf);
        Vector3 position = source.Destination.transform.position;
        position.x += xOffset;
        copy.Destination.transform.position = position;
        copy.Destination.transform.localRotation = source.Destination.transform.localRotation;
        copy.Destination.transform.localScale = source.Destination.transform.localScale;

        if (source.DestinationRenderer != null && copy.DestinationRenderer != null)
        {
            copy.DestinationRenderer.enabled = source.DestinationRenderer.enabled;
            copy.DestinationRenderer.sharedMaterial = source.DestinationRenderer.sharedMaterial;
        }
    }

    private sealed class RouteCopySet
    {
        internal SeamJoin? Join;
        internal int Revision;
        internal bool Active;
        internal readonly Route Source;
        internal readonly Route Negative;
        internal readonly Route Positive;

        internal RouteCopySet(Route source, Route negative, Route positive)
        {
            Source = source;
            Negative = negative;
            Positive = positive;
        }
    }
}
