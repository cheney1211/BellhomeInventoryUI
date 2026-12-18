using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using TMProOld;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.ResourceManagement.ResourceLocations;
using UnityEngine.ResourceManagement.ResourceProviders;
using UnityEngine.SceneManagement;

namespace BellhomeInventoryUI;

internal sealed class ExtractedBoardBundle : IDisposable
{
    private static readonly FieldInfo? PaneField =
        AccessTools.Field(typeof(CollectionViewBoard), "pane");

    private static readonly FieldInfo? PaneAnimatorField =
        AccessTools.Field(typeof(InventoryPaneStandalone), "paneAnimator");

    private static readonly FieldInfo? HeadingTemplateField =
        AccessTools.Field(typeof(CollectionViewBoard), "headingTemplate");

    public GameObject HostObject { get; }
    public CollectionViewBoard Board { get; }
    public PortableCollectionBoardOwner Owner { get; }
    public Vector3 HudCameraRelativeOffset { get; }
    public bool HasHudCameraOffset { get; }
    public bool IsCanvasHosted { get; }
    public bool HasRetainedBundleHandle => _retainedSceneBundleHandle.HasValue && _retainedSceneBundleHandle.Value.IsValid();

    private readonly bool _requiresReextractOutsideBellhome;
    private AsyncOperationHandle<SceneInstance>? _retainedSceneBundleHandle;

    public ExtractedBoardBundle(
        GameObject hostObject,
        CollectionViewBoard board,
        PortableCollectionBoardOwner owner,
        Vector3 hudCameraRelativeOffset,
        bool hasHudCameraOffset,
        bool isCanvasHosted,
        AsyncOperationHandle<SceneInstance>? retainedSceneBundleHandle,
        bool requiresReextractOutsideBellhome)
    {
        HostObject = hostObject;
        Board = board;
        Owner = owner;
        HudCameraRelativeOffset = hudCameraRelativeOffset;
        HasHudCameraOffset = hasHudCameraOffset;
        IsCanvasHosted = isCanvasHosted;
        _retainedSceneBundleHandle = retainedSceneBundleHandle;
        _requiresReextractOutsideBellhome = requiresReextractOutsideBellhome;
    }

    public bool IsUsableInCurrentScene()
    {
        if (HostObject == null || Board == null)
        {
            return false;
        }

        // If cloned on the fast path while standing inside Belltown_Room_Spare (without holding an
        // Addressables bundle handle), leaving Bellhome lets GameManager unload Bellhome's AssetBundle,
        // which strips sprites/materials/AnimatorController from the clone. Re-extract once via
        // Addressables (OnlyReleaseSceneOnHandleRelease) to permanently retain the bundle assets.
        if (_requiresReextractOutsideBellhome)
        {
            Scene bellhome = SceneManager.GetSceneByName(SceneIsolationPatches.BellhomeSceneName);
            if (!bellhome.IsValid() || !bellhome.isLoaded)
            {
                return false;
            }
        }

        InventoryPaneStandalone? pane =
            PaneField?.GetValue(Board) as InventoryPaneStandalone
            ?? Board.GetComponent<InventoryPaneStandalone>();
        if (pane != null)
        {
            Animator? animator = PaneAnimatorField?.GetValue(pane) as Animator;
            if (animator != null && animator.runtimeAnimatorController == null)
            {
                return false;
            }
        }

        TMP_Text? headingTemplate = HeadingTemplateField?.GetValue(Board) as TMP_Text;
        if (headingTemplate != null && headingTemplate.font == null)
        {
            return false;
        }

        return true;
    }

    public void AlignToHudCamera()
    {
        if (IsCanvasHosted || Board == null)
        {
            return;
        }

        Camera? hudCamera = GameCameras.instance != null ? GameCameras.instance.hudCamera : null;
        if (hudCamera != null && HasHudCameraOffset)
        {
            Board.transform.position = hudCamera.transform.position + HudCameraRelativeOffset;
        }
    }

    public void Dispose()
    {
        if (HostObject != null)
        {
            UnityEngine.Object.Destroy(HostObject);
        }

        if (_retainedSceneBundleHandle.HasValue && _retainedSceneBundleHandle.Value.IsValid())
        {
            Addressables.Release(_retainedSceneBundleHandle.Value);
            _retainedSceneBundleHandle = null;
        }
    }
}

/// <summary>
/// Silently extracts a DontDestroyOnLoad clone of Bellhome's CollectionViewBoard and its
/// detached section metadata from Belltown_Room_Spare, using Addressables (with BuildSettings
/// SceneManager fallback) and strict Harmony/sceneLoaded isolation.
/// </summary>
internal sealed class BellhomeBoardExtractor
{
    private static readonly FieldInfo? DeskBoardField =
        AccessTools.Field(typeof(CollectionViewerDesk), "board");

    private static readonly FieldInfo? DeskSectionsField =
        AccessTools.Field(typeof(CollectionViewerDesk), "sections");

    private static readonly FieldInfo? AdditiveSceneNameField =
        AccessTools.Field(typeof(SceneAdditiveLoadConditional), "sceneNameToLoad");

    private static readonly FieldInfo? AdditiveAltSceneNameField =
        AccessTools.Field(typeof(SceneAdditiveLoadConditional), "altSceneNameToLoad");

    private static readonly FieldInfo? HeadingTemplateField =
        AccessTools.Field(typeof(CollectionViewBoard), "headingTemplate");

    private static readonly FieldInfo? TemplateItemField =
        AccessTools.Field(
            typeof(InventoryItemListManager<CollectionViewBoardItem, ICollectionViewerItem>),
            "templateItem");

    private static readonly FieldInfo? ItemListField =
        AccessTools.Field(
            typeof(InventoryItemListManager<CollectionViewBoardItem, ICollectionViewerItem>),
            "itemList");

    private static readonly string[] AddressableKeyCandidates =
    [
        $"Scenes/{SceneIsolationPatches.BellhomeSceneName}",
        SceneIsolationPatches.BellhomeSceneName
    ];

    private readonly ManualLogSource _logger;
    private readonly Func<bool> _alwaysShowAllSections;
    private readonly Func<bool> _allowRemoteMementoDeposit;

    public BellhomeBoardExtractor(
        ManualLogSource logger,
        Func<bool> alwaysShowAllSections,
        Func<bool> allowRemoteMementoDeposit)
    {
        _logger = logger;
        _alwaysShowAllSections = alwaysShowAllSections;
        _allowRemoteMementoDeposit = allowRemoteMementoDeposit;
    }

    public IEnumerator ExtractCoroutine(Action<ExtractedBoardBundle?> onComplete)
    {
        // Fast path: if the player is already inside Belltown_Room_Spare, clone directly without loading/unloading.
        // Mark requiresReextractOutsideBellhome=true so once the player leaves Bellhome and GameManager unloads
        // Bellhome's AssetBundle, the next open outside Bellhome re-extracts via Addressables and retains the bundle.
        Scene existingScene = SceneManager.GetSceneByName(SceneIsolationPatches.BellhomeSceneName);
        if (existingScene.IsValid() && existingScene.isLoaded)
        {
            ExtractedBoardBundle? directBundle = TryCloneFromScene(
                existingScene,
                retainedHandle: null,
                requiresReextractOutsideBellhome: true);
            if (directBundle != null)
            {
                directBundle.HostObject.SetActive(true);
                directBundle.Board.gameObject.SetActive(true);
                directBundle.AlignToHudCamera();
                // Allow one frame for Awake/Start on InventoryPaneStandalone and InventoryItemGrid to finish.
                yield return null;
                if (directBundle.Board != null && directBundle.Board.gameObject.activeSelf)
                {
                    directBundle.Board.gameObject.SetActive(false);
                }

                _logger.LogDebug("Successfully cloned Bellhome CollectionViewBoard directly from active Bellhome scene.");
            }

            onComplete(directBundle);
            yield break;
        }

        AsyncOperationHandle<SceneInstance>? retainedBundleHandle = null;
        Scene loadedTempScene = default;
        bool loadedViaAddressables = false;
        ExtractedBoardBundle? extracted = null;

        void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (mode == LoadSceneMode.Additive && scene.name == SceneIsolationPatches.BellhomeSceneName)
            {
                SilenceAndDeactivateSceneRoots(scene);
            }
        }

        SceneIsolationPatches.IsExtractingBellhome = true;
        SceneManager.sceneLoaded += OnSceneLoaded;

        try
        {
            if (SceneUtility.GetBuildIndexByScenePath(SceneIsolationPatches.BellhomeSceneName) >= 0)
            {
                AsyncOperation? loadOp = SceneManager.LoadSceneAsync(
                    SceneIsolationPatches.BellhomeSceneName,
                    LoadSceneMode.Additive);

                if (loadOp == null)
                {
                    _logger.LogError($"SceneManager.LoadSceneAsync returned null for {SceneIsolationPatches.BellhomeSceneName}.");
                    onComplete(null);
                    yield break;
                }

                while (!loadOp.isDone)
                {
                    yield return null;
                }

                loadedTempScene = SceneManager.GetSceneByName(SceneIsolationPatches.BellhomeSceneName);
            }
            else
            {
                IResourceLocation? sceneLocation = null;

                foreach (string key in AddressableKeyCandidates)
                {
                    AsyncOperationHandle<IList<IResourceLocation>> locHandle =
                        Addressables.LoadResourceLocationsAsync(key, typeof(SceneInstance));
                    yield return locHandle;

                    if (locHandle.Status == AsyncOperationStatus.Succeeded
                        && locHandle.Result != null
                        && locHandle.Result.Count > 0)
                    {
                        sceneLocation = locHandle.Result[0];
                        Addressables.Release(locHandle);
                        break;
                    }

                    Addressables.Release(locHandle);
                }

                if (sceneLocation == null)
                {
                    _logger.LogError($"Could not locate Addressable scene for '{SceneIsolationPatches.BellhomeSceneName}'.");
                    onComplete(null);
                    yield break;
                }

                // OnlyReleaseSceneOnHandleRelease lets us unload the temporary Scene entity via
                // SceneManager.UnloadSceneAsync while keeping its AssetBundle resident so sprites/materials
                // exclusively referenced by CollectionViewBoard never unload.
                AsyncOperationHandle<SceneInstance> sceneHandle = Addressables.LoadSceneAsync(
                    sceneLocation,
                    LoadSceneMode.Additive,
                    SceneReleaseMode.OnlyReleaseSceneOnHandleRelease,
                    activateOnLoad: true);

                yield return sceneHandle;

                if (sceneHandle.Status != AsyncOperationStatus.Succeeded)
                {
                    _logger.LogError($"Addressables.LoadSceneAsync failed for '{SceneIsolationPatches.BellhomeSceneName}': {sceneHandle.OperationException}");
                    if (sceneHandle.IsValid())
                    {
                        Addressables.Release(sceneHandle);
                    }

                    onComplete(null);
                    yield break;
                }

                loadedViaAddressables = true;
                retainedBundleHandle = sceneHandle;
                loadedTempScene = sceneHandle.Result.Scene;
            }

            if (loadedTempScene.IsValid() && loadedTempScene.isLoaded)
            {
                // Ensure all roots are inactive before cloning (in case sceneLoaded fired earlier/differently).
                SilenceAndDeactivateSceneRoots(loadedTempScene);
                extracted = TryCloneFromScene(
                    loadedTempScene,
                    retainedBundleHandle,
                    requiresReextractOutsideBellhome: false);
            }
            else
            {
                _logger.LogError($"Temporary scene '{SceneIsolationPatches.BellhomeSceneName}' was not valid/loaded after async load.");
            }

            if (loadedTempScene.IsValid() && loadedTempScene.isLoaded)
            {
                AsyncOperation? unloadOp = SceneManager.UnloadSceneAsync(loadedTempScene);
                if (unloadOp != null)
                {
                    while (!unloadOp.isDone)
                    {
                        yield return null;
                    }
                }
            }

            // If extraction failed, release the Addressables bundle handle immediately.
            if (extracted == null && loadedViaAddressables && retainedBundleHandle.HasValue && retainedBundleHandle.Value.IsValid())
            {
                Addressables.Release(retainedBundleHandle.Value);
                retainedBundleHandle = null;
            }
        }
        finally
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            SceneIsolationPatches.IsExtractingBellhome = false;
        }

        if (extracted != null)
        {
            // Activate the DontDestroyOnLoad host now that Belltown_Room_Spare is completely unloaded,
            // so CollectionViewBoard.Awake() runs cleanly in persistent context, then settle one frame for Start().
            extracted.HostObject.SetActive(true);
            extracted.Board.gameObject.SetActive(true);
            extracted.AlignToHudCamera();
            yield return null;
            if (extracted.Board != null && extracted.Board.gameObject.activeSelf)
            {
                extracted.Board.gameObject.SetActive(false);
            }

            _logger.LogDebug("Successfully extracted and cached Bellhome CollectionViewBoard.");
        }

        onComplete(extracted);
    }

    private static void SilenceAndDeactivateSceneRoots(Scene scene)
    {
        if (!scene.IsValid() || !scene.isLoaded)
        {
            return;
        }

        GameObject[] roots = scene.GetRootGameObjects();
        for (int i = 0; i < roots.Length; i++)
        {
            GameObject root = roots[i];
            if (root == null)
            {
                continue;
            }

            AudioSource[] audioSources = root.GetComponentsInChildren<AudioSource>(includeInactive: true);
            for (int j = 0; j < audioSources.Length; j++)
            {
                AudioSource src = audioSources[j];
                if (src != null)
                {
                    src.Stop();
                    src.enabled = false;
                }
            }

            if (root.activeSelf)
            {
                root.SetActive(false);
            }
        }
    }

    private ExtractedBoardBundle? TryCloneFromScene(
        Scene scene,
        AsyncOperationHandle<SceneInstance>? retainedHandle,
        bool requiresReextractOutsideBellhome)
    {
        List<Scene> candidateScenes = new() { scene };

        // When extracting directly from an already-loaded Bellhome scene, also inspect any
        // other currently loaded scenes in case Bellhome furniture/desks live in an additive sub-scene.
        if (!SceneIsolationPatches.IsExtractingBellhome)
        {
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene loaded = SceneManager.GetSceneAt(i);
                if (loaded.IsValid() && loaded.isLoaded && loaded != scene)
                {
                    candidateScenes.Add(loaded);
                }
            }
        }

        List<CollectionViewerDesk> allDesks = new();
        List<CollectionViewBoard> allBoards = new();

        foreach (Scene s in candidateScenes)
        {
            GameObject[] roots = s.GetRootGameObjects();
            for (int i = 0; i < roots.Length; i++)
            {
                GameObject root = roots[i];
                if (root == null)
                {
                    continue;
                }

                allDesks.AddRange(root.GetComponentsInChildren<CollectionViewerDesk>(includeInactive: true));
                allBoards.AddRange(root.GetComponentsInChildren<CollectionViewBoard>(includeInactive: true));

                if (s == scene)
                {
                    SceneAdditiveLoadConditional[] loaders =
                        root.GetComponentsInChildren<SceneAdditiveLoadConditional>(includeInactive: true);
                    for (int j = 0; j < loaders.Length; j++)
                    {
                        string primary = AdditiveSceneNameField?.GetValue(loaders[j]) as string ?? string.Empty;
                        string alt = AdditiveAltSceneNameField?.GetValue(loaders[j]) as string ?? string.Empty;
                        _logger.LogDebug(
                            $"Bellhome SceneAdditiveLoadConditional on '{loaders[j].name}': scene='{primary}', alt='{alt}'");
                    }
                }
            }
        }

        _logger.LogDebug($"Bellhome scan found {allDesks.Count} CollectionViewerDesk(s) and {allBoards.Count} CollectionViewBoard(s).");

        // Log every discovered desk and board owner so we always pick the richest owner.
        ICollectionViewBoardOwner? bestOwner = null;
        int bestSectionCount = -1;
        bool bestOwnerActive = false;
        CollectionViewBoard? sourceBoard = null;

        for (int i = 0; i < allBoards.Count; i++)
        {
            CollectionViewBoard b = allBoards[i];
            ICollectionViewBoardOwner? boardOwner = b.Owner;
            int ownerSections = boardOwner?.Sections?.Count ?? -1;
            _logger.LogDebug(
                $"  Board[{i}] '{GetHierarchyPath(b.transform)}' (scene='{b.gameObject.scene.name}', active={b.gameObject.activeInHierarchy}, owner={boardOwner?.GetType().Name ?? "null"}, ownerSections={ownerSections})");

            if (boardOwner != null && ownerSections > bestSectionCount)
            {
                bestOwner = boardOwner;
                bestSectionCount = ownerSections;
                bestOwnerActive = true;
                sourceBoard = b;
            }
        }

        for (int i = 0; i < allDesks.Count; i++)
        {
            CollectionViewerDesk d = allDesks[i];
            IReadOnlyList<ICollectionViewBoardSection>? ifaceSections = ((ICollectionViewBoardOwner)d).Sections;
            int ifaceCount = ifaceSections?.Count ?? 0;
            int rawFieldCount = DeskSectionsField?.GetValue(d) is ICollection rawCol ? rawCol.Count : -1;
            CollectionViewBoard? linkedBoard = DeskBoardField?.GetValue(d) as CollectionViewBoard;

            _logger.LogDebug(
                $"  Desk[{i}] '{GetHierarchyPath(d.transform)}' (scene='{d.gameObject.scene.name}', active={d.gameObject.activeInHierarchy}, Sections={ifaceCount}, rawField={rawFieldCount}, board={(linkedBoard != null ? linkedBoard.name : "null")})");

            int effectiveCount = Math.Max(ifaceCount, rawFieldCount);
            bool isBetter = effectiveCount > bestSectionCount
                || (effectiveCount == bestSectionCount && d.gameObject.activeInHierarchy && !bestOwnerActive);

            if (isBetter)
            {
                bestOwner = d;
                bestSectionCount = effectiveCount;
                bestOwnerActive = d.gameObject.activeInHierarchy;
                if (linkedBoard != null)
                {
                    sourceBoard = linkedBoard;
                }
            }
        }

        if (sourceBoard == null && allBoards.Count > 0)
        {
            sourceBoard = allBoards[0];
        }

        if (sourceBoard == null)
        {
            _logger.LogError($"Could not find CollectionViewBoard in scene '{scene.name}'.");
            return null;
        }

        if (bestOwner == null)
        {
            _logger.LogError($"Could not find any ICollectionViewBoardOwner in scene '{scene.name}'.");
            return null;
        }

        // Prefer the raw serialized 'sections' list on CollectionViewerDesk if it has more entries
        // than the runtime Sections property, otherwise use bestOwner.Sections.
        List<ICollectionViewBoardSection> extractedRawSections = new();
        if (bestOwner is CollectionViewerDesk bestDesk
            && DeskSectionsField?.GetValue(bestDesk) is IEnumerable rawEnum)
        {
            foreach (object? entry in rawEnum)
            {
                if (entry is ICollectionViewBoardSection sec)
                {
                    extractedRawSections.Add(sec);
                }
            }
        }

        IReadOnlyList<ICollectionViewBoardSection>? propSections = bestOwner.Sections;
        IReadOnlyList<ICollectionViewBoardSection> rawSections =
            (propSections != null && propSections.Count >= extractedRawSections.Count)
                ? propSections
                : extractedRawSections;

        if (rawSections.Count == 0)
        {
            _logger.LogWarning("Selected Bellhome owner has no sections configured.");
        }

        // Determine if sourceBoard lives inside a scene-local Canvas.
        Canvas? localCanvas = sourceBoard.GetComponentInParent<Canvas>(includeInactive: true);
        bool isCanvasHosted = localCanvas != null && localCanvas.gameObject.scene == sourceBoard.gameObject.scene;
        GameObject cloneSource = isCanvasHosted ? localCanvas!.gameObject : sourceBoard.gameObject;

        // Capture world transform and HUD camera offset before cloning.
        Vector3 worldPos = sourceBoard.transform.position;
        Quaternion worldRot = cloneSource.transform.rotation;
        Vector3 worldScale = cloneSource.transform.lossyScale;

        Camera? hudCamera = GameCameras.instance != null ? GameCameras.instance.hudCamera : null;
        bool hasHudOffset = hudCamera != null;
        Vector3 hudOffset = hasHudOffset ? (worldPos - hudCamera!.transform.position) : Vector3.zero;

        // Create an inactive DontDestroyOnLoad host + asset anchor so Instantiate does NOT run Awake()
        // while Belltown_Room_Spare is still loaded, and cloned ScriptableObject lists are pinned
        // against Resources.UnloadUnusedAssets() and Bellhome's AssetBundle.Unload(true).
        GameObject host = new("BellhomeInventoryUI_BoardHost");
        host.SetActive(false);
        UnityEngine.Object.DontDestroyOnLoad(host);
        PersistentAssetAnchor assetAnchor = host.AddComponent<PersistentAssetAnchor>();

        List<ICollectionViewBoardSection> portableSections = new();
        for (int i = 0; i < rawSections.Count; i++)
        {
            ICollectionViewBoardSection? rawSection = rawSections[i];
            if (rawSection != null)
            {
                portableSections.Add(new PortableCollectionSection(
                    rawSection,
                    assetAnchor,
                    _alwaysShowAllSections,
                    _allowRemoteMementoDeposit));
            }
        }

        PortableCollectionBoardOwner customOwner = new(
            portableSections,
            _allowRemoteMementoDeposit,
            _logger);

        GameObject clonedRoot = UnityEngine.Object.Instantiate(cloneSource, host.transform);
        clonedRoot.name = cloneSource.name + "_PortableClone";
        if (!isCanvasHosted)
        {
            clonedRoot.transform.position = worldPos;
            clonedRoot.transform.rotation = worldRot;
            clonedRoot.transform.localScale = worldScale;
        }

        // Re-enable any AudioSources on the clone that were disabled during SilenceAndDeactivateSceneRoots.
        AudioSource[] clonedAudio = clonedRoot.GetComponentsInChildren<AudioSource>(includeInactive: true);
        for (int i = 0; i < clonedAudio.Length; i++)
        {
            if (clonedAudio[i] != null)
            {
                clonedAudio[i].enabled = true;
            }
        }

        CollectionViewBoard? clonedBoard = clonedRoot.GetComponentInChildren<CollectionViewBoard>(includeInactive: true);
        if (clonedBoard == null)
        {
            _logger.LogError("Cloned Bellhome UI root did not contain CollectionViewBoard.");
            UnityEngine.Object.Destroy(host);
            return null;
        }

        // Purge any pre-existing runtime clones inherited from the source board (e.g. old
        // "Heading Template(Clone)" children, previously spawned CollectionViewBoardItems,
        // and pre-spawned InventoryCursor instances) BEFORE Awake()/UpdateList() run on the clone.
        // CollectionViewBoard.headingMap is non-serialized and starts empty on the clone, so
        // leaving old Heading Template(Clone) objects behind would cause duplicate headings.
        PurgePreExistingRuntimeClones(clonedBoard);

        return new ExtractedBoardBundle(
            host,
            clonedBoard,
            customOwner,
            hudOffset,
            hasHudOffset,
            isCanvasHosted,
            retainedHandle,
            requiresReextractOutsideBellhome);
    }

    private void PurgePreExistingRuntimeClones(CollectionViewBoard clonedBoard)
    {
        int removedHeadings = 0;
        int removedItems = 0;
        int removedCursors = 0;

        TMP_Text? headingTemplate = HeadingTemplateField?.GetValue(clonedBoard) as TMP_Text;
        if (headingTemplate != null && headingTemplate.transform.parent != null)
        {
            Transform headingParent = headingTemplate.transform.parent;
            string templateName = headingTemplate.name;

            for (int i = headingParent.childCount - 1; i >= 0; i--)
            {
                Transform child = headingParent.GetChild(i);
                if (child == headingTemplate.transform)
                {
                    continue;
                }

                if (child.name.StartsWith(templateName, StringComparison.Ordinal)
                    && child.name.Contains("(Clone)"))
                {
                    UnityEngine.Object.DestroyImmediate(child.gameObject);
                    removedHeadings++;
                }
            }
        }

        CollectionViewBoardItem? templateItem = TemplateItemField?.GetValue(clonedBoard) as CollectionViewBoardItem;
        InventoryItemGrid? itemGrid = ItemListField?.GetValue(clonedBoard) as InventoryItemGrid;
        Transform? itemsContainer = templateItem != null
            ? templateItem.transform.parent
            : itemGrid?.transform;

        if (itemsContainer != null)
        {
            CollectionViewBoardItem[] existingItems =
                itemsContainer.GetComponentsInChildren<CollectionViewBoardItem>(includeInactive: true);
            for (int i = 0; i < existingItems.Length; i++)
            {
                CollectionViewBoardItem item = existingItems[i];
                if (item == null || item == templateItem)
                {
                    continue;
                }

                UnityEngine.Object.DestroyImmediate(item.gameObject);
                removedItems++;
            }
        }

        // If cloned from an already-awake board (e.g. while standing inside Belltown_Room_Spare),
        // destroy any previously spawned InventoryCursor so clonedBoard.Awake() creates a single fresh one.
        InventoryCursor[] existingCursors =
            clonedBoard.GetComponentsInChildren<InventoryCursor>(includeInactive: true);
        for (int i = 0; i < existingCursors.Length; i++)
        {
            InventoryCursor cursor = existingCursors[i];
            if (cursor != null)
            {
                UnityEngine.Object.DestroyImmediate(cursor.gameObject);
                removedCursors++;
            }
        }

        if (removedHeadings > 0 || removedItems > 0 || removedCursors > 0)
        {
            _logger.LogDebug(
                $"Purged pre-existing clones from Bellhome board before init: " +
                $"headings={removedHeadings}, items={removedItems}, cursors={removedCursors}.");
        }
    }

    private static string GetHierarchyPath(Transform t)
    {
        List<string> parts = new();
        Transform? current = t;
        while (current != null)
        {
            parts.Add(current.name);
            current = current.parent;
        }

        parts.Reverse();
        return string.Join("/", parts);
    }
}
