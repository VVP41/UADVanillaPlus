using HarmonyLib;
using Il2Cpp;
using Il2CppTMPro;
using MelonLoader;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using static UADVanillaPlus.Harmony.CampaignMapWrapVisualPatch;

namespace UADVanillaPlus.Harmony;

// Side markers relay input to vanilla. Selection and movement stay with
// the original button and never depend on the side the player clicked.
internal static class CampaignMapWrapMarkers
{
    private static readonly Dictionary<IntPtr, DynamicMarkerCopySet> DynamicMarkerCopies = new();
    private static bool LoggedDynamicMarkerCopies;
    private static Vector3 ViewCenter;
    private static float HalfWidth;
    private static float HalfHeight;
    internal static int Count => DynamicMarkerCopies.Count;

    internal static void SetView(Vector3 center, float halfWidth, float halfHeight)
    {
        // Include a margin for icon offsets and text at all zoom levels.
        float padding = Mathf.Max(1.5f, halfHeight * 0.25f);
        ViewCenter = center;
        HalfWidth = halfWidth + padding;
        HalfHeight = halfHeight + padding;
    }

    internal static void Clear()
    {
        foreach (DynamicMarkerCopySet copies in DynamicMarkerCopies.Values)
            DestroyDynamicMarkerCopySet(copies);
        DynamicMarkerCopies.Clear();
        HalfWidth = HalfHeight = 0f;
        LoggedDynamicMarkerCopies = false;
    }

    internal static void SyncDynamicMarkerCopies(CampaignMapElement source, float scale)
    {
        if ((!IsVisualLapActive(-1) && !IsVisualLapActive(1)) || source == null || source.Pointer == IntPtr.Zero)
            return;

        // Vanilla visits every port, fleet and event when the camera moves.
        // Reject offscreen copies before allocating, casting or copying UI.
        float width = CurrentMapWidth();
        Vector3 world = source.WorldPos;
        bool inRow = Mathf.Abs(world.z - ViewCenter.z) <= HalfHeight;
        bool left = inRow && IsVisualLapActive(-1) && Mathf.Abs(world.x - width - ViewCenter.x) <= HalfWidth;
        bool right = inRow && IsVisualLapActive(1) && Mathf.Abs(world.x + width - ViewCenter.x) <= HalfWidth;
        if (!left && !right)
        {
            if (DynamicMarkerCopies.TryGetValue(source.Pointer, out DynamicMarkerCopySet? previous))
            {
                SetActiveIfChanged(previous.Negative, false);
                SetActiveIfChanged(previous.Positive, false);
            }
            return;
        }

        CampaignMap? map = CampaignMap.Instance;
        MapUI? mapUi = map?.UIMap;
        if (IsWrapClone(source.gameObject) || !IsActive(map) || mapUi == null || mapUi.UICanvas == null ||
            !IsSupportedDynamicMarker(source, mapUi))
            return;

        DynamicMarkerCopySet? copies = GetOrCreateDynamicMarkerCopies(source);
        if (copies == null)
            return;

        SyncDynamicMarkerCopy(copies.Negative, copies.NegativeVisuals, source, mapUi, world, left, -width, scale);
        SyncDynamicMarkerCopy(copies.Positive, copies.PositiveVisuals, source, mapUi, world, right, width, scale);
    }

    internal static void SetDynamicLapActive(int lap, bool active)
    {
        if (active)
            return;

        foreach (DynamicMarkerCopySet copies in DynamicMarkerCopies.Values)
        {
            GameObject? copy = lap < 0 ? copies.Negative : copies.Positive;
            if (copy != null)
                SetActiveIfChanged(copy, false);
        }
    }

    private static DynamicMarkerCopySet? GetOrCreateDynamicMarkerCopies(CampaignMapElement source)
    {
        IntPtr key = source.Pointer;
        if (DynamicMarkerCopies.TryGetValue(key, out DynamicMarkerCopySet? existing) &&
            existing.Source != null &&
            existing.Negative != null &&
            existing.Positive != null)
        {
            return existing;
        }

        if (existing != null)
        {
            DynamicMarkerCopies.Remove(key);
            DestroyDynamicMarkerCopySet(existing);
        }

        DynamicMarkerKind kind = DynamicMarkerKindFor(source);
        GameObject? negative = CreateDynamicMarkerCopy(source, "NegativeX", kind);
        GameObject? positive = CreateDynamicMarkerCopy(source, "PositiveX", kind);
        if (negative == null || positive == null)
        {
            if (negative != null)
                UnityEngine.Object.Destroy(negative);
            if (positive != null)
                UnityEngine.Object.Destroy(positive);
            return null;
        }

        DynamicMarkerCopySet created = new(source, negative, positive);
        DynamicMarkerCopies[key] = created;

        if (!LoggedDynamicMarkerCopies)
        {
            LoggedDynamicMarkerCopies = true;
            Melon<UADVanillaPlusMod>.Logger.Msg("UADVP map wrap: syncing wrapped dynamic marker copies.");
        }

        return created;
    }

    private static GameObject? CreateDynamicMarkerCopy(CampaignMapElement source, string sideName, DynamicMarkerKind kind)
    {
        if (source?.gameObject == null || source.transform.parent == null)
            return null;

        GameObject copy = UnityEngine.Object.Instantiate(source.gameObject, source.transform.parent);
        copy.name = $"UADVP_WrapDynamic_{sideName}_{kind}_{source.gameObject.name}";
        copy.SetActive(false);
        copy.transform.SetSiblingIndex(source.transform.GetSiblingIndex());
        DisableDynamicCloneInteractivity(copy);
        DisableColliders(copy);
        if (kind == DynamicMarkerKind.Port)
            ConfigurePortCloneClickProxy(source, copy);
        else if (kind == DynamicMarkerKind.TaskForce)
            ConfigureTaskForceCloneClickProxy(source, copy);
        else if (kind == DynamicMarkerKind.Event)
            ConfigureEventCloneClickProxy(source, copy);

        return copy;
    }

    private static void SyncDynamicMarkerCopy(
        GameObject copy,
        DynamicMarkerVisualCache visuals,
        CampaignMapElement source,
        MapUI mapUi,
        Vector3 sourceWorld,
        bool visible,
        float xOffset,
        float scale)
    {
        if (copy == null || source == null)
            return;

        if (!visible || !source.gameObject.activeSelf)
        {
            SetActiveIfChanged(copy, false);
            return;
        }

        Vector3 wrappedWorld = sourceWorld;
        wrappedWorld.x += xOffset;

        Vector3 wrappedUiPosition = mapUi.WorldToUISpace(mapUi.UICanvas, wrappedWorld);

        SetActiveIfChanged(copy, true);

        if (copy.TryGetComponent(out ShipUI shipCopy))
        {
            shipCopy.offset = source.TryCast<ShipUI>()?.offset ?? shipCopy.offset;
            shipCopy.UpdatePositionScale(wrappedUiPosition, scale);
            SyncDynamicCloneVisuals(visuals, xOffset);
            return;
        }

        CampaignMapElement? copyElement = copy.GetComponent<CampaignMapElement>();
        if (copyElement != null)
        {
            copyElement.UpdatePositionScale(wrappedUiPosition, scale);
            SyncDynamicCloneVisuals(visuals, xOffset);
        }
    }

    private static bool IsSupportedDynamicMarker(CampaignMapElement source, MapUI mapUi)
    {
        if (source.TryCast<PortUI>() != null)
            return IsChildOf(source.transform, mapUi.PortsRoot);

        if (source.TryCast<ShipUI>() != null)
            return IsChildOf(source.transform, mapUi.ShipsRoot);

        if (source.TryCast<EventUI>() != null)
            return IsChildOf(source.transform, mapUi.EventsRoot);

        return false;
    }

    private static DynamicMarkerKind DynamicMarkerKindFor(CampaignMapElement source)
    {
        if (source.TryCast<PortUI>() != null)
            return DynamicMarkerKind.Port;

        if (source.TryCast<ShipUI>() != null)
            return DynamicMarkerKind.TaskForce;

        if (source.TryCast<EventUI>() != null)
            return DynamicMarkerKind.Event;

        return DynamicMarkerKind.Unknown;
    }

    private static bool IsChildOf(Transform? child, Transform? parent)
    {
        if (child == null || parent == null)
            return false;

        Transform? current = child;
        while (current != null)
        {
            if (current == parent)
                return true;

            current = current.parent;
        }

        return false;
    }

    private static bool IsWrapClone(GameObject? gameObject)
    {
        return gameObject != null && gameObject.name.StartsWith("UADVP_WrapDynamic_", StringComparison.Ordinal);
    }

    private static int DisableDynamicCloneInteractivity(GameObject root)
    {
        int disabled = 0;

        Graphic[] graphics = root.GetComponentsInChildren<Graphic>(true);
        foreach (Graphic graphic in graphics)
        {
            if (graphic != null)
                graphic.raycastTarget = false;
        }

        CanvasGroup[] canvasGroups = root.GetComponentsInChildren<CanvasGroup>(true);
        foreach (CanvasGroup canvasGroup in canvasGroups)
        {
            if (canvasGroup == null)
                continue;

            canvasGroup.interactable = false;
            canvasGroup.blocksRaycasts = false;
        }

        Behaviour[] behaviours = root.GetComponentsInChildren<Behaviour>(true);
        foreach (Behaviour behaviour in behaviours)
        {
            if (behaviour == null || IsDynamicCloneVisualBehaviour(behaviour))
                continue;

            behaviour.enabled = false;
            disabled++;
        }

        return disabled;
    }

    private static void ConfigurePortCloneClickProxy(CampaignMapElement source, GameObject copy)
    {
        PortUI? sourcePort = source.TryCast<PortUI>();
        PortUI? copyPort = copy.GetComponent<PortUI>();
        Button? sourceButton = sourcePort?.PortButton;
        Button? proxyButton = copyPort?.PortButton ?? copy.GetComponentInChildren<Button>(true);
        if (sourcePort == null || sourceButton == null || proxyButton == null)
            return;

        EnableProxyButtonRaycastPath(copy, proxyButton);

        proxyButton.onClick.RemoveAllListeners();
        proxyButton.onClick.AddListener(new System.Action(() => ProxyPortClick(sourcePort, null)));

        OnClickH clickProxy = proxyButton.gameObject.AddComponent<OnClickH>();
        clickProxy.action = new System.Action<PointerEventData>(eventData => ProxyPortClick(sourcePort, eventData));

        OnEnter enterProxy = proxyButton.gameObject.AddComponent<OnEnter>();
        enterProxy.action = new System.Action(() => ProxyPortEnter(sourcePort));

        OnLeave leaveProxy = proxyButton.gameObject.AddComponent<OnLeave>();
        leaveProxy.action = new System.Action(() => ProxyPortLeave(sourcePort));
    }

    private static void ConfigureTaskForceCloneClickProxy(CampaignMapElement source, GameObject copy)
    {
        ShipUI? sourceShip = source.TryCast<ShipUI>();
        ShipUI? copyShip = copy.GetComponent<ShipUI>();
        Button? sourceButton = sourceShip?.Btn;
        Button? proxyButton = copyShip?.Btn ?? copy.GetComponentInChildren<Button>(true);
        if (sourceShip == null || sourceButton == null || proxyButton == null)
            return;

        EnableProxyButtonRaycastPath(copy, proxyButton);

        proxyButton.onClick.RemoveAllListeners();
        proxyButton.onClick.AddListener(new System.Action(() => ProxyTaskForceClick(sourceShip, null)));

        OnClickH clickProxy = proxyButton.gameObject.AddComponent<OnClickH>();
        clickProxy.action = new System.Action<PointerEventData>(eventData => ProxyTaskForceClick(sourceShip, eventData));

        OnEnter enterProxy = proxyButton.gameObject.AddComponent<OnEnter>();
        enterProxy.action = new System.Action(() => ProxyTaskForceEnter(sourceShip));

        OnLeave leaveProxy = proxyButton.gameObject.AddComponent<OnLeave>();
        leaveProxy.action = new System.Action(() => ProxyTaskForceLeave(sourceShip));
    }

    private static void ConfigureEventCloneClickProxy(CampaignMapElement source, GameObject copy)
    {
        EventUI? sourceEvent = source.TryCast<EventUI>();
        EventUI? copyEvent = copy.GetComponent<EventUI>();
        Button? sourceButton = sourceEvent?.Btn;
        Button? proxyButton = copyEvent?.Btn ?? copy.GetComponentInChildren<Button>(true);
        if (sourceEvent == null || sourceButton == null || proxyButton == null)
            return;

        EnableProxyButtonRaycastPath(copy, proxyButton);

        proxyButton.onClick.RemoveAllListeners();
        proxyButton.onClick.AddListener(new System.Action(() => ProxyEventClick(sourceEvent, null)));

        OnClickH clickProxy = proxyButton.gameObject.AddComponent<OnClickH>();
        clickProxy.action = new System.Action<PointerEventData>(eventData => ProxyEventClick(sourceEvent, eventData));

        OnEnter enterProxy = proxyButton.gameObject.AddComponent<OnEnter>();
        enterProxy.action = new System.Action(() => ProxyEventEnter(sourceEvent));

        OnLeave leaveProxy = proxyButton.gameObject.AddComponent<OnLeave>();
        leaveProxy.action = new System.Action(() => ProxyEventLeave(sourceEvent));
    }

    private static void EnableProxyButtonRaycastPath(GameObject copy, Button proxyButton)
    {
        CanvasGroup[] canvasGroups = copy.GetComponentsInChildren<CanvasGroup>(true);
        foreach (CanvasGroup canvasGroup in canvasGroups)
        {
            if (canvasGroup == null)
                continue;

            canvasGroup.interactable = true;
            canvasGroup.blocksRaycasts = true;
        }

        proxyButton.enabled = true;
        proxyButton.interactable = true;

        Graphic? targetGraphic = proxyButton.targetGraphic;
        if (targetGraphic != null)
            targetGraphic.raycastTarget = true;

        Graphic[] buttonGraphics = proxyButton.GetComponentsInChildren<Graphic>(true);
        foreach (Graphic graphic in buttonGraphics)
        {
            if (graphic != null)
                graphic.raycastTarget = true;
        }
    }

    private static void ProxyPortClick(PortUI sourcePort, PointerEventData? eventData)
    {
        Button? sourceButton = sourcePort?.PortButton;
        if (sourceButton == null)
            return;

        OnClickH? sourceClick = sourceButton.GetComponent<OnClickH>();
        if (sourceClick?.action != null && eventData != null)
        {
            sourceClick.action.Invoke(eventData);
            return;
        }

        sourceButton.onClick.Invoke();
    }

    private static void ProxyPortEnter(PortUI sourcePort)
    {
        Button? sourceButton = sourcePort?.PortButton;
        OnEnter? sourceEnter = sourceButton?.GetComponent<OnEnter>();
        sourceEnter?.action?.Invoke();
    }

    private static void ProxyPortLeave(PortUI sourcePort)
    {
        Button? sourceButton = sourcePort?.PortButton;
        OnLeave? sourceLeave = sourceButton?.GetComponent<OnLeave>();
        sourceLeave?.action?.Invoke();
    }

    private static void ProxyTaskForceClick(ShipUI sourceShip, PointerEventData? eventData)
    {
        if (sourceShip == null)
            return;

        Button? sourceButton = sourceShip.Btn;
        if (sourceButton == null)
            return;

        OnClickH? sourceClick = sourceButton.GetComponent<OnClickH>();
        if (sourceClick?.action != null && eventData != null)
        {
            sourceClick.action.Invoke(eventData);
            return;
        }

        if (eventData != null)
            sourceShip.OnPointerClick(eventData);

        sourceButton.onClick.Invoke();
    }

    private static void ProxyTaskForceEnter(ShipUI sourceShip)
    {
        Button? sourceButton = sourceShip == null ? null : sourceShip.Btn;
        OnEnter? sourceEnter = sourceButton?.GetComponent<OnEnter>();
        sourceEnter?.action?.Invoke();
    }

    private static void ProxyTaskForceLeave(ShipUI sourceShip)
    {
        Button? sourceButton = sourceShip == null ? null : sourceShip.Btn;
        OnLeave? sourceLeave = sourceButton?.GetComponent<OnLeave>();
        sourceLeave?.action?.Invoke();
    }

    private static void ProxyEventClick(EventUI sourceEvent, PointerEventData? eventData)
    {
        Button? sourceButton = sourceEvent?.Btn;
        if (sourceButton == null)
            return;

        OnClickH? sourceClick = sourceButton.GetComponent<OnClickH>();
        if (sourceClick?.action != null && eventData != null)
        {
            sourceClick.action.Invoke(eventData);
            return;
        }

        sourceButton.onClick.Invoke();
    }

    private static void ProxyEventEnter(EventUI sourceEvent)
    {
        Button? sourceButton = sourceEvent == null ? null : sourceEvent.Btn;
        OnEnter? sourceEnter = sourceButton?.GetComponent<OnEnter>();
        sourceEnter?.action?.Invoke();
    }

    private static void ProxyEventLeave(EventUI sourceEvent)
    {
        Button? sourceButton = sourceEvent == null ? null : sourceEvent.Btn;
        OnLeave? sourceLeave = sourceButton?.GetComponent<OnLeave>();
        sourceLeave?.action?.Invoke();
    }

    private static void SyncDynamicCloneVisuals(DynamicMarkerVisualCache visuals, float xOffset)
    {
        if (!visuals.IsUsable)
            return;

        SyncDynamicCloneGraphics(visuals);
        SyncTaskForceTonnageIndicatorClone(visuals);
        SyncDynamicCloneTextLayout(visuals);
        SyncDynamicCloneLineRenderers(visuals, xOffset);
    }

    private static void SyncTaskForceTonnageIndicatorClone(DynamicMarkerVisualCache visuals)
    {
        if (visuals.SourceShip != null && visuals.CopyShip != null)
            CampaignTaskForceTonnageIndicatorPatch.SyncWrappedClone(visuals.SourceShip, visuals.CopyShip);
    }

    private static void SyncDynamicCloneGraphics(DynamicMarkerVisualCache visuals)
    {
        Graphic[] sourceGraphics = visuals.SourceGraphics;
        Graphic[] copyGraphics = visuals.CopyGraphics;
        int count = Mathf.Min(sourceGraphics.Length, copyGraphics.Length);

        for (int i = 0; i < count; i++)
        {
            Graphic sourceGraphic = sourceGraphics[i];
            Graphic copyGraphic = copyGraphics[i];
            if (sourceGraphic == null || copyGraphic == null)
                continue;

            copyGraphic.enabled = sourceGraphic.enabled;
            copyGraphic.color = sourceGraphic.color;
            copyGraphic.material = sourceGraphic.material;

            Image? sourceImage = sourceGraphic.TryCast<Image>();
            Image? copyImage = copyGraphic.TryCast<Image>();
            if (sourceImage == null || copyImage == null)
                continue;

            copyImage.sprite = sourceImage.sprite;
            copyImage.overrideSprite = sourceImage.overrideSprite;
            copyImage.type = sourceImage.type;
            copyImage.preserveAspect = sourceImage.preserveAspect;
            copyImage.fillCenter = sourceImage.fillCenter;
            copyImage.fillMethod = sourceImage.fillMethod;
            copyImage.fillOrigin = sourceImage.fillOrigin;
            copyImage.fillAmount = sourceImage.fillAmount;
            copyImage.fillClockwise = sourceImage.fillClockwise;
        }
    }

    private static void SyncDynamicCloneLineRenderers(DynamicMarkerVisualCache visuals, float xOffset)
    {
        LineRenderer[] sourceLines = visuals.SourceLines;
        LineRenderer[] copyLines = visuals.CopyLines;
        int count = Mathf.Min(sourceLines.Length, copyLines.Length);

        for (int i = 0; i < count; i++)
        {
            LineRenderer sourceLine = sourceLines[i];
            LineRenderer copyLine = copyLines[i];
            if (sourceLine == null || copyLine == null)
                continue;

            SetActiveIfChanged(copyLine.gameObject, sourceLine.gameObject.activeSelf);
            copyLine.enabled = sourceLine.enabled;
            copyLine.useWorldSpace = sourceLine.useWorldSpace;
            copyLine.positionCount = sourceLine.positionCount;
            copyLine.sharedMaterial = sourceLine.sharedMaterial;
            copyLine.startWidth = sourceLine.startWidth;
            copyLine.endWidth = sourceLine.endWidth;
            copyLine.startColor = sourceLine.startColor;
            copyLine.endColor = sourceLine.endColor;

            for (int point = 0; point < sourceLine.positionCount; point++)
            {
                Vector3 position = sourceLine.GetPosition(point);
                if (sourceLine.useWorldSpace)
                    position.x += xOffset;
                copyLine.SetPosition(point, position);
            }
        }
    }

    private static void SyncDynamicCloneTextLayout(DynamicMarkerVisualCache visuals)
    {
        TMP_Text[] sourceTexts = visuals.SourceTexts;
        TMP_Text[] copyTexts = visuals.CopyTexts;
        int count = Mathf.Min(sourceTexts.Length, copyTexts.Length);

        for (int i = 0; i < count; i++)
        {
            TMP_Text sourceText = sourceTexts[i];
            TMP_Text copyText = copyTexts[i];
            if (sourceText == null || copyText == null)
                continue;

            copyText.enabled = sourceText.enabled;
            copyText.text = sourceText.text;
            copyText.alignment = sourceText.alignment;
            copyText.fontSize = sourceText.fontSize;
            copyText.fontSizeMin = sourceText.fontSizeMin;
            copyText.fontSizeMax = sourceText.fontSizeMax;
            copyText.enableAutoSizing = sourceText.enableAutoSizing;
            copyText.enableWordWrapping = sourceText.enableWordWrapping;
            copyText.overflowMode = sourceText.overflowMode;
            copyText.color = sourceText.color;
            copyText.margin = sourceText.margin;

            RectTransform? sourceRect = sourceText.rectTransform;
            RectTransform? copyRect = copyText.rectTransform;
            if (sourceRect == null || copyRect == null)
                continue;

            copyRect.anchorMin = sourceRect.anchorMin;
            copyRect.anchorMax = sourceRect.anchorMax;
            copyRect.pivot = sourceRect.pivot;
            copyRect.anchoredPosition = sourceRect.anchoredPosition;
            copyRect.sizeDelta = sourceRect.sizeDelta;
            copyRect.offsetMin = sourceRect.offsetMin;
            copyRect.offsetMax = sourceRect.offsetMax;
            copyRect.localRotation = sourceRect.localRotation;
            copyRect.localScale = sourceRect.localScale;
        }
    }

    private static bool IsDynamicCloneVisualBehaviour(Behaviour behaviour)
    {
        if (behaviour.TryCast<Graphic>() != null ||
            behaviour.TryCast<CanvasGroup>() != null ||
            behaviour.TryCast<BaseMeshEffect>() != null)
        {
            return true;
        }

        string typeName = behaviour.GetIl2CppType().FullName ?? behaviour.GetIl2CppType().Name;
        return typeName.Contains("TextMeshPro", StringComparison.OrdinalIgnoreCase) ||
               typeName.Contains("TMPro", StringComparison.OrdinalIgnoreCase);
    }

    internal static void CleanupDynamicMarkerCopies()
    {
        if (DynamicMarkerCopies.Count == 0)
            return;

        List<IntPtr>? deadKeys = null;
        foreach (KeyValuePair<IntPtr, DynamicMarkerCopySet> marker in DynamicMarkerCopies)
        {
            DynamicMarkerCopySet copies = marker.Value;
            if (copies.Source != null && copies.Negative != null && copies.Positive != null)
                continue;

            deadKeys ??= new List<IntPtr>();
            deadKeys.Add(marker.Key);
            DestroyDynamicMarkerCopySet(copies);
        }

        if (deadKeys == null)
            return;

        foreach (IntPtr key in deadKeys)
            DynamicMarkerCopies.Remove(key);
    }

    private static void DestroyDynamicMarkerCopySet(DynamicMarkerCopySet copies)
    {
        DestroyCopy(copies.Negative);
        DestroyCopy(copies.Positive);
    }

    private enum DynamicMarkerKind
    {
        Unknown,
        Port,
        TaskForce,
        Event
    }

    private sealed class DynamicMarkerCopySet
    {
        internal readonly CampaignMapElement Source;
        internal readonly GameObject Negative;
        internal readonly GameObject Positive;
        internal readonly DynamicMarkerVisualCache NegativeVisuals;
        internal readonly DynamicMarkerVisualCache PositiveVisuals;

        internal DynamicMarkerCopySet(CampaignMapElement source, GameObject negative, GameObject positive)
        {
            Source = source;
            Negative = negative;
            Positive = positive;
            NegativeVisuals = new DynamicMarkerVisualCache(source.gameObject, negative);
            PositiveVisuals = new DynamicMarkerVisualCache(source.gameObject, positive);
        }
    }

    private sealed class DynamicMarkerVisualCache
    {
        internal readonly GameObject Source;
        internal readonly GameObject Copy;
        internal readonly ShipUI? SourceShip;
        internal readonly ShipUI? CopyShip;
        internal readonly Graphic[] SourceGraphics;
        internal readonly Graphic[] CopyGraphics;
        internal readonly LineRenderer[] SourceLines;
        internal readonly LineRenderer[] CopyLines;
        internal readonly TMP_Text[] SourceTexts;
        internal readonly TMP_Text[] CopyTexts;

        internal DynamicMarkerVisualCache(GameObject source, GameObject copy)
        {
            Source = source;
            Copy = copy;
            SourceShip = source != null ? source.GetComponent<ShipUI>() : null;
            CopyShip = copy != null ? copy.GetComponent<ShipUI>() : null;
            SourceGraphics = source != null ? source.GetComponentsInChildren<Graphic>(true) : Array.Empty<Graphic>();
            CopyGraphics = copy != null ? copy.GetComponentsInChildren<Graphic>(true) : Array.Empty<Graphic>();
            SourceLines = source != null ? source.GetComponentsInChildren<LineRenderer>(true) : Array.Empty<LineRenderer>();
            CopyLines = copy != null ? copy.GetComponentsInChildren<LineRenderer>(true) : Array.Empty<LineRenderer>();
            SourceTexts = source != null ? source.GetComponentsInChildren<TMP_Text>(true) : Array.Empty<TMP_Text>();
            CopyTexts = copy != null ? copy.GetComponentsInChildren<TMP_Text>(true) : Array.Empty<TMP_Text>();
        }

        internal bool IsUsable => Source != null && Copy != null;
    }

}

[HarmonyPatch(typeof(CampaignMapElement), nameof(CampaignMapElement.UpdatePositionScale))]
internal static class CampaignMapWrapElementPositionPatch
{
    [HarmonyPostfix]
    private static void Postfix(CampaignMapElement __instance, float scale)
    {
        CampaignMapWrapMarkers.SyncDynamicMarkerCopies(__instance, scale);
    }
}

[HarmonyPatch(typeof(ShipUI), nameof(ShipUI.UpdatePositionScale))]
internal static class CampaignMapWrapShipPositionPatch
{
    [HarmonyPostfix]
    private static void Postfix(ShipUI __instance, float scale)
    {
        CampaignMapWrapMarkers.SyncDynamicMarkerCopies(__instance, scale);
    }
}
