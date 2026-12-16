using HarmonyLib;
using Il2Cpp;
using MelonLoader;
using UADVanillaPlus.GameData;
using UnityEngine;

namespace UADVanillaPlus.Harmony;

// The original map owns campaign state. Side maps contain visual copies
// and raycast targets only. See CampaignMapWrapGeometry for input conversion.
[HarmonyPatch(typeof(CampaignMap))]
internal static class CampaignMapWrapVisualPatch
{
    private const int OverlayRetryFrameInterval = 180;
    private const int DynamicCleanupFrameInterval = 300;
    private const float VisibleSideMapPadding = 1.5f;

    // These are passive world renderers. Leave them resident so Unity culls
    // them spatially instead of reactivating thousands at the Pacific seam.
    private static readonly List<GameObject> StaticCopies = new();
    private static readonly List<Renderer> HiddenBorders = new();
    private static CampaignMap? Owner;
    internal static CampaignMapWrapGeometry Geometry { get; private set; }
    internal static float CurrentMapWidth() => Geometry.Width;
    internal static bool IsActive(CampaignMap? map)
        => Geometry.Width > 0f && map != null && Owner == map && ModSettings.CampaignMapWraparoundEnabled;

    private static int BorderAttempts;
    private static bool BordersReady;
    private static int PendingCrossingFrame = -1;
    private static int CrossingSamples;
    private static bool CreatedCountryOverlayCopies;
    private static bool LeftLapVisible;
    private static bool RightLapVisible;
    private static int LastOverlayAttemptFrame;
    private static int LastDynamicCleanupFrame;

    [HarmonyPatch(nameof(CampaignMap.PostInit))]
    [HarmonyPostfix]
    private static void PostfixPostInit(CampaignMap __instance)
    {
        if (ModSettings.CampaignMapWraparoundEnabled)
            CreateWrapCopies(__instance);
    }

    [HarmonyPatch(nameof(CampaignMap.OnDestroy))]
    [HarmonyPostfix]
    private static void PostfixOnDestroy(CampaignMap __instance)
    {
        if (Owner?.Pointer == __instance.Pointer)
            ClearWrapObjects();
    }

    internal static void ApplyCurrentSetting()
    {
        CampaignMap? map = CampaignMap.Instance;
        if (ModSettings.CampaignMapWraparoundEnabled)
        {
            if (map != null)
                CreateWrapCopies(map);
            return;
        }

        if (Geometry.Width == 0f)
            return;

        ClearWrapObjects();
        MapUI.ForceRefresh = true;
        Melon<UADVanillaPlusMod>.Logger.Msg("UADVP map wrap: restored vanilla borders and map controls.");
    }

    internal static void RuntimeUpdate(Cam cam, CampaignMap map, bool crossed)
    {
        // Read the completed frame on the following update. This is total
        // frame time, including native work, not a profiler for this patch.
        int frame = Time.frameCount;
        if (PendingCrossingFrame >= 0 && frame != PendingCrossingFrame)
        {
            if (frame == PendingCrossingFrame + 1)
                Melon<UADVanillaPlusMod>.Logger.Msg(
                    $"UADVP map wrap: crossing frame {PendingCrossingFrame}, {Time.unscaledDeltaTime * 1000f:0.0} ms total, cached markers={CampaignMapWrapMarkers.Count}.");
            PendingCrossingFrame = -1;
        }
        if (crossed && CrossingSamples < 4)
        {
            PendingCrossingFrame = frame;
            CrossingSamples++;
        }

        RefreshVisibleSideMaps(cam);

        if (Time.frameCount - LastDynamicCleanupFrame >= DynamicCleanupFrameInterval)
        {
            LastDynamicCleanupFrame = Time.frameCount;
            CampaignMapWrapMarkers.CleanupDynamicMarkerCopies();
        }

        if ((!CreatedCountryOverlayCopies || !BordersReady) && frame - LastOverlayAttemptFrame >= OverlayRetryFrameInterval)
        {
            LastOverlayAttemptFrame = Time.frameCount;
            if (!CreatedCountryOverlayCopies)
                TryCreateDelayedCountryOverlayCopies(map);
            if (!BordersReady)
                TryCreateBorders();
        }
    }

    private static void CreateWrapCopies(CampaignMap map)
    {
        ClearWrapObjects();

        if (map == null || map.MapRenderer == null)
            return;

        Renderer mapRenderer = map.MapRenderer;
        if (!CampaignMapWrapGeometry.TryCreate(mapRenderer.bounds, CampaignMap.mapWidth, out var geometry))
        {
            Melon<UADVanillaPlusMod>.Logger.Warning("UADVP map wrap: invalid renderer bounds. Keeping vanilla camera controls.");
            return;
        }

        GameObject mapObject = mapRenderer.gameObject;
        Mesh? mapMesh = mapObject.GetComponent<MeshFilter>()?.sharedMesh;
        if (mapMesh == null)
        {
            Melon<UADVanillaPlusMod>.Logger.Warning("UADVP map wrap skipped: map mesh was not ready.");
            return;
        }

        Texture? mapTexture = mapRenderer.sharedMaterial == null ? null : mapRenderer.sharedMaterial.mainTexture;
        if (mapTexture == null)
        {
            Melon<UADVanillaPlusMod>.Logger.Warning("UADVP map wrap skipped: map texture was not ready.");
            return;
        }

        Owner = map;
        Geometry = geometry;
        try
        {
            CreateMapCopy(mapRenderer, mapObject, mapMesh, -1, "NegativeX");
            CreateMapCopy(mapRenderer, mapObject, mapMesh, 1, "PositiveX");
            CreateNativeGridCopies(map);
            CreateStaticVisualLayerCopies(map);
            HideHorizontalBorders(mapObject.transform.parent);
            TryCreateBorders();
            RefreshVisibleSideMaps(Cam.Instance);
            MapUI.ForceRefresh = true;
            Melon<UADVanillaPlusMod>.Logger.Msg(
                $"UADVP map wrap: width={geometry.Width:0.###}, mesh={mapRenderer.bounds.size.x:0.###}, x=[{geometry.MinX:0.###},{geometry.MaxX:0.###}), native movement enabled.");
        }
        catch (Exception ex)
        {
            ClearWrapObjects();
            Melon<UADVanillaPlusMod>.Logger.Warning($"UADVP map wrap setup failed. {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void CreateMapCopy(Renderer sourceRenderer, GameObject sourceObject, Mesh sourceMesh, int lap, string sideName)
    {
        float xOffset = CurrentMapWidth() * lap;
        GameObject copy = new($"UADVP_WrapMap_{sideName}");
        StaticCopies.Add(copy);
        copy.layer = sourceObject.layer;
        copy.tag = sourceObject.tag;
        copy.transform.SetParent(sourceObject.transform.parent, false);
        copy.transform.localPosition = sourceObject.transform.localPosition;
        copy.transform.localRotation = sourceObject.transform.localRotation;
        copy.transform.localScale = sourceObject.transform.localScale;

        Vector3 position = copy.transform.position;
        position.x += xOffset;
        copy.transform.position = position;

        MeshFilter copyFilter = copy.AddComponent<MeshFilter>();
        copyFilter.sharedMesh = sourceMesh;

        MeshRenderer copyRenderer = copy.AddComponent<MeshRenderer>();
        copyRenderer.enabled = sourceRenderer.enabled;
        // Use the native depth and queue. Drawing the ocean at 5000
        // can wash out the route, its destination and the native grid.
        copyRenderer.sharedMaterials = sourceRenderer.sharedMaterials;
        copyRenderer.sortingLayerID = sourceRenderer.sortingLayerID;
        copyRenderer.sortingOrder = sourceRenderer.sortingOrder;

        AddMapRaycastCollider(copy, sourceMesh);
    }

    private static void AddMapRaycastCollider(GameObject copy, Mesh sourceMesh)
    {
        MeshCollider copyCollider = copy.AddComponent<MeshCollider>();
        copyCollider.sharedMesh = sourceMesh;
        copyCollider.convex = false;
        copyCollider.isTrigger = false;
    }

    private static void CreateNativeGridCopies(CampaignMap map)
    {
        Transform? grid = map.transform.root.Find("WorldEx/MapVisualGrid");
        if (grid == null)
        {
            Melon<UADVanillaPlusMod>.Logger.Warning("UADVP map wrap: native grid not found.");
            return;
        }

        CreateOffsetClone(grid.gameObject, -1, "UADVP_WrapNativeGrid_NegativeX");
        CreateOffsetClone(grid.gameObject, 1, "UADVP_WrapNativeGrid_PositiveX");
    }

    private static void CreateStaticVisualLayerCopies(CampaignMap map)
    {
        CreateStaticVisualLayerCopies(map.LabelsAreaRoot, "AreaLabels");
        CreateStaticVisualLayerCopies(map.LabelsProvincesRoot, "ProvinceLabels");
    }

    private static void CreateStaticVisualLayerCopies(Transform? sourceRoot, string layerName)
    {
        if (sourceRoot == null)
        {
            Melon<UADVanillaPlusMod>.Logger.Warning($"UADVP map wrap: {layerName} root not found.");
            return;
        }

        CreateOffsetClone(sourceRoot.gameObject, -1, $"UADVP_WrapStatic_NegativeX_{layerName}");
        CreateOffsetClone(sourceRoot.gameObject, 1, $"UADVP_WrapStatic_PositiveX_{layerName}");
    }

    private static void CreateOffsetClone(GameObject source, int lap, string name)
    {
        float xOffset = CurrentMapWidth() * lap;
        GameObject copy = UnityEngine.Object.Instantiate(source, source.transform.parent);
        StaticCopies.Add(copy);
        copy.name = name;
        copy.transform.localPosition = source.transform.localPosition;
        copy.transform.localRotation = source.transform.localRotation;
        copy.transform.localScale = source.transform.localScale;

        Vector3 position = source.transform.position;
        position.x += xOffset;
        copy.transform.position = position;

        DisableNonRenderingBehaviours(copy);
        DisableColliders(copy);
    }

    private static void RefreshVisibleSideMaps(Cam? cam)
    {
        bool leftVisible = false;
        bool rightVisible = false;

        try
        {
            Camera? camera = cam?.cameraComp;
            if (camera != null)
            {
                float viewHalfHeight = camera.orthographicSize;
                float viewHalfWidth = viewHalfHeight * cam!.screenSizeRation;
                Vector3 position = cam.transform.position;
                CampaignMapWrapMarkers.SetView(position, viewHalfWidth, viewHalfHeight);
                float center = position.x;
                leftVisible = center - viewHalfWidth <= Geometry.MinX + VisibleSideMapPadding;
                rightVisible = center + viewHalfWidth >= Geometry.MaxX - VisibleSideMapPadding;
            }
        }
        catch (Exception ex)
        {
            Melon<UADVanillaPlusMod>.Logger.Warning($"UADVP map wrap side-map visibility failed. {ex.GetType().Name}: {ex.Message}");
        }

        SetVisibleSideMaps(leftVisible, rightVisible);
    }

    private static void SetVisibleSideMaps(bool leftVisible, bool rightVisible)
    {
        if (leftVisible == LeftLapVisible && rightVisible == RightLapVisible)
            return;

        LeftLapVisible = leftVisible;
        RightLapVisible = rightVisible;
        CampaignMapWrapMarkers.SetDynamicLapActive(-1, leftVisible);
        CampaignMapWrapMarkers.SetDynamicLapActive(1, rightVisible);
        CampaignMapWrapRoutes.SetVisibility(leftVisible, rightVisible);
        // Newly visible markers need a vanilla position pass even on a stationary live toggle.
        MapUI.ForceRefresh = true;
    }

    internal static bool IsVisualLapActive(int lap)
        => lap == 0 || (lap < 0 && LeftLapVisible) || (lap > 0 && RightLapVisible);

    internal static void SetActiveIfChanged(GameObject obj, bool active)
    {
        if (obj != null && obj.activeSelf != active)
            obj.SetActive(active);
    }

    private static void TryCreateDelayedCountryOverlayCopies(CampaignMap map)
    {
        if (!CountryOverlayMaterialsReady(map))
            return;

        CreatedCountryOverlayCopies = true;
        int createdCopies = CreateCountryOverlayCopies(map);
        RefreshVisibleSideMaps(Cam.Instance);
        Melon<UADVanillaPlusMod>.Logger.Msg($"UADVP map wrap: copied {createdCopies} country overlay renderers.");
    }

    private static bool CountryOverlayMaterialsReady(CampaignMap map)
    {
        CampaignBordersManager? bordersManager = map.bordersManager;
        if (bordersManager == null || bordersManager.Countries == null)
            return false;

        foreach (CampaignBordersManager.Country country in bordersManager.Countries)
        {
            if (country == null || country.MeshObjects == null)
                continue;

            for (int i = 0; i < country.MeshObjects.Count; i++)
            {
                MeshRenderer? renderer = country.MeshObjects[i];
                if (renderer == null)
                    continue;

                Material[] materials = renderer.sharedMaterials;
                for (int j = 0; j < materials.Length; j++)
                {
                    Material material = materials[j];
                    if (material != null && StripInstanceSuffix(material.name).StartsWith("player-", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }

        return false;
    }

    private static int CreateCountryOverlayCopies(CampaignMap map)
    {
        CampaignBordersManager? bordersManager = map.bordersManager;
        if (bordersManager == null || bordersManager.Countries == null)
            return 0;

        int createdCopies = 0;
        foreach (CampaignBordersManager.Country country in bordersManager.Countries)
        {
            if (country == null || country.MeshObjects == null)
                continue;

            for (int i = 0; i < country.MeshObjects.Count; i++)
            {
                MeshRenderer? sourceRenderer = country.MeshObjects[i];
                if (sourceRenderer == null)
                    continue;

                if (CreateMeshPair(sourceRenderer))
                    createdCopies += 2;
            }
        }

        return createdCopies;
    }

    // World.unity has a separate /BordersMesh root with three mesh children.
    // MapUI changes the live BordersMaterial alpha when zooming. Share that
    // material and the original meshes, without cloning the manager or UI.
    private static void TryCreateBorders()
    {
        BorderAttempts++;
        GameObject? root = GameObject.Find("/BordersMesh");
        if (root == null)
            root = GameObject.Find("BordersMesh");
        int pairs = 0;
        if (root != null)
        {
            MeshRenderer[] renderers = root.GetComponentsInChildren<MeshRenderer>(true);
            foreach (MeshRenderer renderer in renderers)
            {
                if (renderer != null && !renderer.gameObject.name.StartsWith("UADVP_", StringComparison.Ordinal) &&
                    CreateMeshPair(renderer))
                    pairs++;
            }
        }

        if (pairs > 0)
        {
            BordersReady = true;
            Melon<UADVanillaPlusMod>.Logger.Msg($"UADVP map wrap: mirrored {pairs} BordersMesh renderers per side.");
        }
        else if (BorderAttempts >= 4)
        {
            BordersReady = true;
            Melon<UADVanillaPlusMod>.Logger.Warning("UADVP map wrap: World/BordersMesh unavailable. Side outlines skipped.");
        }
    }

    private static bool CreateMeshPair(MeshRenderer source)
    {
        Mesh? mesh = source.GetComponent<MeshFilter>()?.sharedMesh;
        if (mesh == null)
            return false;

        Material[] materials = source.sharedMaterials;
        Transform original = source.transform;
        for (int lap = -1; lap <= 1; lap += 2)
        {
            GameObject copy = new($"UADVP_WrapMesh_{lap}_{source.name}");
            StaticCopies.Add(copy);
            copy.layer = source.gameObject.layer;
            copy.transform.SetParent(original.parent, false);
            copy.transform.localRotation = original.localRotation;
            copy.transform.localScale = original.localScale;
            Vector3 position = original.position;
            position.x += CurrentMapWidth() * lap;
            copy.transform.position = position;
            copy.AddComponent<MeshFilter>().sharedMesh = mesh;

            MeshRenderer renderer = copy.AddComponent<MeshRenderer>();
            renderer.enabled = source.enabled;
            renderer.sortingLayerID = source.sortingLayerID;
            renderer.sortingOrder = source.sortingOrder;
            renderer.sharedMaterials = materials;
            SetActiveIfChanged(copy, source.gameObject.activeSelf);
        }
        return true;
    }

    private static int DisableNonRenderingBehaviours(GameObject root)
    {
        int disabled = 0;
        MonoBehaviour[] behaviours = root.GetComponentsInChildren<MonoBehaviour>(true);
        foreach (MonoBehaviour behaviour in behaviours)
        {
            if (behaviour == null || IsRenderingBehaviour(behaviour))
                continue;

            behaviour.enabled = false;
            disabled++;
        }

        return disabled;
    }

    private static bool IsRenderingBehaviour(MonoBehaviour behaviour)
    {
        string typeName = behaviour.GetIl2CppType().FullName ?? behaviour.GetIl2CppType().Name;
        return typeName.Contains("TextMeshPro", StringComparison.OrdinalIgnoreCase) ||
               typeName.Contains("TMPro", StringComparison.OrdinalIgnoreCase);
    }

    internal static int DisableColliders(GameObject root)
    {
        int disabled = 0;
        Component[] components = root.GetComponentsInChildren<Component>(true);
        foreach (Component component in components)
        {
            if (component == null)
                continue;

            string typeName = component.GetIl2CppType().FullName ?? component.GetIl2CppType().Name;
            if (!typeName.Contains("Collider", StringComparison.OrdinalIgnoreCase))
                continue;

            UnityEngine.Object.Destroy(component);
            disabled++;
        }

        return disabled;
    }

    private static void HideHorizontalBorders(Transform? mapParent)
    {
        if (mapParent == null)
            return;

        string[] borderNames = { "BorderLeft", "BorderRight" };
        foreach (string borderName in borderNames)
        {
            Transform? border = mapParent.Find(borderName);
            if (border == null)
            {
                Melon<UADVanillaPlusMod>.Logger.Warning($"UADVP map wrap: border not found: {borderName}");
                continue;
            }

            Renderer[] renderers = border.GetComponentsInChildren<Renderer>(true);
            foreach (Renderer renderer in renderers)
            {
                if (renderer == null || !renderer.enabled)
                    continue;

                HiddenBorders.Add(renderer);
                renderer.enabled = false;
            }
        }
    }

    private static string StripInstanceSuffix(string value)
    {
        return value.Replace(" (Instance)", "");
    }

    private static void ClearWrapObjects()
    {
        Owner = null;
        Geometry = default;
        LeftLapVisible = RightLapVisible = false;

        foreach (Renderer border in HiddenBorders)
            if (border != null)
                border.enabled = true;
        HiddenBorders.Clear();

        foreach (GameObject copy in StaticCopies)
            DestroyCopy(copy);
        StaticCopies.Clear();

        CampaignMapWrapMarkers.Clear();
        CampaignMapWrapRoutes.Clear();

        CreatedCountryOverlayCopies = false;
        BordersReady = false;
        BorderAttempts = 0;
        CrossingSamples = 0;
        PendingCrossingFrame = -1;
        LastOverlayAttemptFrame = 0;
        LastDynamicCleanupFrame = 0;
    }

    internal static void DestroyCopy(GameObject? copy)
    {
        if (copy == null)
            return;

        // Destroy is deferred. Disable raycasts immediately on a live toggle.
        copy.SetActive(false);
        UnityEngine.Object.Destroy(copy);
    }
}
