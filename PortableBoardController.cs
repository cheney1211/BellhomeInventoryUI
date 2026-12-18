using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using BepInEx.Logging;
using GlobalEnums;
using HarmonyLib;
using TMProOld;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BellhomeInventoryUI;

/// <summary>
/// Manages hotkey opening, lazy extraction, refreshing latest PlayerData on every open,
/// hero/pause/vanilla-inventory locking without freezing Time.timeScale, native UI Cancel (A)
/// closing, remote memento deposit safety, and emergency cleanup.
/// </summary>
internal sealed class PortableBoardController : MonoBehaviour
{
    private enum BoardState
    {
        Closed,
        Extracting,
        Opening,
        Open,
        Closing
    }

    private static readonly FieldInfo? PaneField =
        AccessTools.Field(typeof(CollectionViewBoard), "pane");

    private static readonly FieldInfo? InputField =
        AccessTools.Field(typeof(CollectionViewBoard), "input");

    private static readonly FieldInfo? CursorField =
        AccessTools.Field(typeof(InventoryItemManager), "cursor");

    private static readonly FieldInfo? IsPaneOpenCompleteField =
        AccessTools.Field(typeof(CollectionViewBoard), "isPaneOpenComplete");

    private static readonly FieldInfo? HeadingMapField =
        AccessTools.Field(typeof(CollectionViewBoard), "headingMap");

    private static readonly FieldInfo? NewItemsAppearRoutineField =
        AccessTools.Field(typeof(CollectionViewBoard), "newItemsAppearRoutine");

    private static readonly FieldInfo? DidBlockInputField =
        AccessTools.Field(typeof(CollectionViewBoard), "didBlockInput");

    private static readonly FieldInfo? CurrentItemListField =
        AccessTools.Field(typeof(CollectionViewBoard), "currentItemList");

    private static readonly FieldInfo? ReverseSectionMapField =
        AccessTools.Field(typeof(CollectionViewBoard), "reverseSectionMap");

    private static readonly FieldInfo? SpawnedIconOverridesField =
        AccessTools.Field(typeof(CollectionViewBoardItem), "_spawnedIconOverrides");

    private static readonly FieldInfo? HeroControlRelinquishedField =
        AccessTools.Field(typeof(HeroController), "controlReqlinquished");

    private static readonly FieldInfo? HeroAcceptingInputField =
        AccessTools.Field(typeof(HeroController), "acceptingInput");

    private static readonly FieldInfo? GmHasFinishedEnteringSceneField =
        AccessTools.Field(typeof(GameManager), "hasFinishedEnteringScene");

    private static readonly FieldInfo? InputHandlerAcceptingInputField =
        AccessTools.Field(typeof(InputHandler), "acceptingInput");

    private readonly object _heroInputBlocker = new();

    private ManualLogSource _logger = null!;
    private ConfigEntry<KeyboardShortcut> _toggleKey = null!;
    private ConfigEntry<bool> _requireBellhomeUnlock = null!;
    private BellhomeBoardExtractor _extractor = null!;

    private ExtractedBoardBundle? _bundle;
    private InventoryPaneStandalone? _cachedPane;
    private GameManager? _subscribedGm;
    private Coroutine? _openWatchdogRoutine;
    private BoardState _state = BoardState.Closed;
    private bool _locksAcquired;
    private bool _relinquishedControlMyself;

    public void Initialize(
        ManualLogSource logger,
        ConfigEntry<KeyboardShortcut> toggleKey,
        ConfigEntry<bool> requireBellhomeUnlock,
        ConfigEntry<bool> alwaysShowAllSections,
        ConfigEntry<bool> allowRemoteMementoDeposit)
    {
        _logger = logger;
        _toggleKey = toggleKey;
        _requireBellhomeUnlock = requireBellhomeUnlock;
        _extractor = new BellhomeBoardExtractor(
            logger,
            () => alwaysShowAllSections.Value,
            () => allowRemoteMementoDeposit.Value);

        SceneIsolationPatches.ReturningToMainMenu += OnReturningToMainMenu;
        SceneManager.activeSceneChanged += OnActiveSceneChanged;
    }

    private void Update()
    {
        EnsureGameManagerSubscriptions();

        // Guard against unexpected state transitions (death, forced cutscene, scene switch, quit to menu),
        // and continuously ensure Hornet stays locked while our portable board is active.
        if (_state is BoardState.Extracting or BoardState.Opening or BoardState.Open or BoardState.Closing)
        {
            GameManager? gm = GameManager.instance;
            if (gm == null || gm.GameState != GameState.PLAYING || gm.IsInSceneTransition)
            {
                if (_state != BoardState.Extracting)
                {
                    ForceResetOnInterruption();
                }

                return;
            }

            HeroController? hc = HeroController.instance;
            if (hc != null && !IsHeroControlRelinquished(hc))
            {
                hc.RelinquishControl();
            }
        }

        if (_toggleKey == null || !_toggleKey.Value.IsDown())
        {
            return;
        }

        // Open via configured hotkey; closing uses the original UI Cancel button (e.g. A key).
        if (_state == BoardState.Closed && CanOpenNow())
        {
            StartCoroutine(OpenBoardFlowCoroutine());
        }
    }

    private void OnDestroy()
    {
        SceneIsolationPatches.ReturningToMainMenu -= OnReturningToMainMenu;
        SceneManager.activeSceneChanged -= OnActiveSceneChanged;
        StopOpenWatchdog();
        UnsubscribeGameManagerEvents();
        ReleaseCachedBundle();

        if (_locksAcquired)
        {
            ReleaseLocksImmediate();
        }

        SceneIsolationPatches.IsPortableBoardOpen = false;
    }

    private bool CanOpenNow()
    {
        GameManager? gm = GameManager.instance;
        if (gm == null
            || gm.GameState != GameState.PLAYING
            || gm.isPaused
            || gm.IsInSceneTransition
            || GameManager.IsWaitingForSceneReady
            || !HasFinishedEnteringScene(gm))
        {
            return false;
        }

        InputHandler? ih = InputHandler.Instance;
        if (ih == null || !IsInputHandlerAccepting(ih))
        {
            return false;
        }

        // Do not open while time is paused/frozen (e.g. vanilla Inventory or pause transition).
        if (Time.timeScale <= 0.01f)
        {
            return false;
        }

        // Reject if vanilla Inventory FSM is open or transitioning.
        PlayMakerFSM? invFsm = gm.inventoryFSM;
        if (invFsm != null)
        {
            string activeState = invFsm.ActiveStateName;
            if (!string.IsNullOrEmpty(activeState)
                && !string.Equals(activeState, "Closed", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(activeState, "Init", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        HeroController? hc = HeroController.instance;
        if (hc == null || !hc.CanOpenInventory())
        {
            return false;
        }

        // Reject if Hornet is already input-blocked (e.g. vanilla Inventory).
        // When resting on a bench (PlayerData.atBench), the bench FSM holds controlReqlinquished=true
        // so Hornet stays seated; allow opening on a bench as long as CanOpenInventory() is true.
        if (hc.IsInputBlocked())
        {
            return false;
        }

        bool isAtBench = PlayerData.instance != null && PlayerData.instance.atBench;
        if (!isAtBench && (IsHeroControlRelinquished(hc) || !IsHeroAcceptingInput(hc)))
        {
            return false;
        }

        if (InventoryPaneInput.IsInputBlocked)
        {
            return false;
        }

        if (_requireBellhomeUnlock != null
            && _requireBellhomeUnlock.Value
            && !HasUnlockedBellhomeCollectionBoard(PlayerData.instance))
        {
            _logger.LogDebug(
                "Portable CollectionViewBoard is locked until Bellhome is unlocked and the collection UI has been opened in Bellhome at least once.");
            return false;
        }

        return true;
    }

    internal static bool HasUnlockedBellhomeCollectionBoard(PlayerData? pd)
    {
        if (pd == null || !pd.BelltownHouseUnlocked || !pd.BelltownHouseVisited)
        {
            return false;
        }

        // In vanilla Silksong, each of the 5 CollectionViewerDesk sections has an UnlockSaveBool
        // that is only set when Hornet interacts with the Bellhome desk in Belltown_Room_Spare.
        return pd.ConstructedMaterium
            || pd.DeskPlacedRelicList
            || pd.DeskPlacedLibrarianList
            || pd.DeskPlacedReelbugList
            || pd.DeskPlacedMementoList;
    }

    private IEnumerator OpenBoardFlowCoroutine()
    {
        AcquireLocks();

        if (_bundle == null || !_bundle.IsUsableInCurrentScene())
        {
            if (_bundle != null)
            {
                _logger.LogDebug("Cached Bellhome board bundle needs re-extraction to retain Bellhome scene assets outside Bellhome.");
                UnsubscribeBoardEvents();
                _bundle.Dispose();
                _bundle = null;
                _cachedPane = null;
            }

            _state = BoardState.Extracting;
            ExtractedBoardBundle? result = null;
            yield return _extractor.ExtractCoroutine(b => result = b);

            if (result == null)
            {
                _logger.LogError("Failed to extract Bellhome CollectionViewBoard; aborting open.");
                _state = BoardState.Closed;
                ReleaseLocksImmediate();
                yield break;
            }

            _bundle = result;
            SubscribeBoardEvents(_bundle.Board);
        }

        // Re-verify game is still in a valid playable state after any async extraction wait.
        GameManager? gm = GameManager.instance;
        if (gm == null || gm.GameState != GameState.PLAYING || gm.IsInSceneTransition)
        {
            HideBoardObjects();
            _state = BoardState.Closed;
            ReleaseLocksImmediate();
            yield break;
        }

        CollectionViewBoard board = _bundle.Board;
        _bundle.HostObject.SetActive(true);
        board.gameObject.SetActive(true);
        _bundle.AlignToHudCamera();

        // Always refresh from the latest PlayerData before opening because CollectionViewBoard.OpenBoard()
        // does not refresh items and CollectionViewBoardItem clears Item = null on every OnPaneEnd.
        // Because _bundle.Owner keeps the same section instances, headingMap reuses cached headings
        // without creating duplicates; SyncCachedHeadingVisibility ensures any newly inactive section's
        // cached heading is hidden (e.g. if AlwaysShowAllSections config was toggled off).
        board.UpdateList(_bundle.Owner);
        SyncCachedHeadingVisibility(board);
        LogBoardRefreshSummary(board, _bundle.Owner);

        if (GetCurrentItemCount(board) <= 0)
        {
            _logger.LogInfo("Bellhome CollectionViewBoard currently has no unlocked items to display.");
            // Deactivate the board immediately so raw un-opened UI elements (prompts/frames) never
            // remain stuck visible and unclosable on screen when OpenBoard() is not called.
            HideBoardObjects();
            _state = BoardState.Closed;
            StartCoroutine(ReleaseLocksNextFrame());
            yield break;
        }

        _state = BoardState.Opening;
        board.OpenBoard();

        Camera? hudCam = GameCameras.instance != null ? GameCameras.instance.hudCamera : null;
        _logger.LogDebug(
            $"Opened portable board: active={board.gameObject.activeInHierarchy}, boardPos={board.transform.position}, " +
            $"hudCamPos={(hudCam != null ? hudCam.transform.position.ToString() : "null")}, " +
            $"hudCamEnabled={(hudCam != null && hudCam.enabled)}, retainedHandle={_bundle.HasRetainedBundleHandle}.");

        StopOpenWatchdog();
        _openWatchdogRoutine = StartCoroutine(OpenAnimationWatchdogCoroutine(board));
    }

    private IEnumerator OpenAnimationWatchdogCoroutine(CollectionViewBoard board)
    {
        // Normally PaneOpenedAnimEnd fires within ~0.25s. If anything prevents the animator
        // from firing the callback (e.g. external timeScale modification), ensure input and
        // cursor still activate so the player can scroll and press Cancel (A) to close.
        yield return new WaitForSecondsRealtime(1.0f);

        _openWatchdogRoutine = null;

        if (_state != BoardState.Opening || board == null)
        {
            yield break;
        }

        _logger.LogWarning(
            $"PaneOpenedAnimEnd did not fire within 1s (Time.timeScale={Time.timeScale:F2}); forcing board interactive state.");

        IsPaneOpenCompleteField?.SetValue(board, true);
        _state = BoardState.Open;

        if (!IsNewItemsRoutineRunning(board))
        {
            board.IsActionsBlocked = false;
            InventoryPaneInput? paneInput =
                InputField?.GetValue(board) as InventoryPaneInput
                ?? board.GetComponent<InventoryPaneInput>();
            if (paneInput != null)
            {
                paneInput.enabled = true;
            }

            InventoryCursor? cursor = CursorField?.GetValue(board) as InventoryCursor;
            if (cursor != null)
            {
                cursor.Activate();
            }

            board.SetSelected(InventoryItemManager.SelectedActionType.Default);
        }
    }

    private void StopOpenWatchdog()
    {
        if (_openWatchdogRoutine != null)
        {
            StopCoroutine(_openWatchdogRoutine);
            _openWatchdogRoutine = null;
        }
    }

    private void OnPaneOpenedAnimEnd()
    {
        StopOpenWatchdog();

        if (_state == BoardState.Opening)
        {
            _state = BoardState.Open;
        }
    }

    private void OnBoardClosed()
    {
        StopOpenWatchdog();

        if (_state == BoardState.Closed)
        {
            return;
        }

        _state = BoardState.Closed;
        StartCoroutine(ReleaseLocksNextFrame());
    }

    private void AcquireLocks()
    {
        if (_locksAcquired)
        {
            return;
        }

        _locksAcquired = true;
        SceneIsolationPatches.IsPortableBoardOpen = true;

        // Match vanilla CollectionViewerDesk (NPCControlBase): relinquish hero control + block hero input
        // without calling GameManager.SetIsInventoryOpen(true), so Time.timeScale remains 1.0 and
        // CollectionViewBoard's open/close/scroll/memento animations run normally while Hornet cannot move.
        // If Hornet is already seated on a bench (controlReqlinquished == true), remember not to call
        // RegainControl() on close so she stays seated.
        HeroController? hc = HeroController.instance;
        if (hc != null)
        {
            if (!IsHeroControlRelinquished(hc))
            {
                hc.RelinquishControl();
                _relinquishedControlMyself = true;
            }
            else
            {
                _relinquishedControlMyself = false;
            }

            hc.AddInputBlocker(_heroInputBlocker);
        }

        InputHandler.Instance?.PreventPause();
    }

    private IEnumerator ReleaseLocksNextFrame()
    {
        // Wait one frame so the Cancel (A) key press that closed the board does not
        // bleed into Hero actions or bench stand-up on the same frame.
        yield return null;
        ReleaseLocksImmediate();
    }

    private void ReleaseLocksImmediate()
    {
        if (!_locksAcquired)
        {
            return;
        }

        _locksAcquired = false;
        bool shouldRegainControl = _relinquishedControlMyself;
        _relinquishedControlMyself = false;
        SceneIsolationPatches.IsPortableBoardOpen = false;

        HeroController? hc = HeroController.instance;
        if (hc != null)
        {
            hc.RemoveInputBlocker(_heroInputBlocker);

            GameManager? gm = GameManager.instance;
            bool isAtBench = PlayerData.instance != null && PlayerData.instance.atBench;
            if (shouldRegainControl
                && !isAtBench
                && gm != null
                && gm.GameState == GameState.PLAYING
                && !gm.IsInSceneTransition)
            {
                hc.RegainControl();
            }
        }

        InputHandler.Instance?.AllowPause();
    }

    private void ForceResetOnInterruption()
    {
        StopOpenWatchdog();
        _logger.LogWarning("Interrupting open Bellhome CollectionViewBoard due to scene or game state change.");

        if (_bundle != null && _bundle.Board != null)
        {
            CollectionViewBoard board = _bundle.Board;
            if (DidBlockInputField?.GetValue(board) is true)
            {
                InventoryPaneInput.IsInputBlocked = false;
                DidBlockInputField.SetValue(board, false);
            }

            if (_cachedPane != null && _cachedPane.IsPaneActive)
            {
                _cachedPane.PaneEnd();
            }
            else
            {
                HideBoardObjects();
            }
        }

        if (GameCameras.instance != null)
        {
            GameCameras.instance.HUDIn();
        }

        _state = BoardState.Closed;
        ReleaseLocksImmediate();
    }

    private void HideBoardObjects()
    {
        if (_bundle == null)
        {
            return;
        }

        if (_bundle.Board != null && _bundle.Board.gameObject.activeSelf)
        {
            _bundle.Board.gameObject.SetActive(false);
        }

        if (_bundle.HostObject != null && _bundle.HostObject.activeSelf)
        {
            _bundle.HostObject.SetActive(false);
        }
    }

    private void SubscribeBoardEvents(CollectionViewBoard board)
    {
        board.BoardClosed += OnBoardClosed;
        _cachedPane = PaneField?.GetValue(board) as InventoryPaneStandalone
            ?? board.GetComponent<InventoryPaneStandalone>();
        if (_cachedPane != null)
        {
            _cachedPane.PaneOpenedAnimEnd += OnPaneOpenedAnimEnd;
        }
    }

    private void UnsubscribeBoardEvents()
    {
        if (_bundle != null && _bundle.Board != null)
        {
            _bundle.Board.BoardClosed -= OnBoardClosed;
        }

        if (_cachedPane != null)
        {
            _cachedPane.PaneOpenedAnimEnd -= OnPaneOpenedAnimEnd;
            _cachedPane = null;
        }
    }

    private void EnsureGameManagerSubscriptions()
    {
        GameManager? gm = GameManager.instance;
        if (gm == _subscribedGm)
        {
            return;
        }

        UnsubscribeGameManagerEvents();

        if (gm == null)
        {
            return;
        }

        gm.NextSceneWillActivate += OnNextSceneWillActivate;
        gm.RefreshLanguageText += OnRefreshLanguageText;
        gm.GameStateChange += OnGameStateChange;
        _subscribedGm = gm;
    }

    private void UnsubscribeGameManagerEvents()
    {
        if (_subscribedGm != null)
        {
            _subscribedGm.NextSceneWillActivate -= OnNextSceneWillActivate;
            _subscribedGm.RefreshLanguageText -= OnRefreshLanguageText;
            _subscribedGm.GameStateChange -= OnGameStateChange;
            _subscribedGm = null;
        }
    }

    private void OnActiveSceneChanged(Scene oldScene, Scene newScene)
    {
        GameManager? gm = GameManager.instance;
        bool isMenu = (gm != null && (gm.IsMenuScene() || gm.IsTitleScreenScene() || gm.GameState == GameState.MAIN_MENU))
            || newScene.name.IndexOf("Menu", StringComparison.OrdinalIgnoreCase) >= 0;

        if (isMenu && _bundle != null)
        {
            _logger.LogDebug($"Disposing cached Bellhome board on menu scene '{newScene.name}'.");
            ReleaseCachedBundle();
        }
    }

    private void OnGameStateChange(GameState newState)
    {
        if (newState == GameState.MAIN_MENU && _bundle != null)
        {
            _logger.LogDebug("Disposing cached Bellhome board and Addressables scene handle on MAIN_MENU.");
            ReleaseCachedBundle();
        }
    }

    private void OnReturningToMainMenu()
    {
        if (_state != BoardState.Closed || _locksAcquired)
        {
            ForceResetOnInterruption();
        }

        // Immediately dispose the cached board and release the Addressables scene handle so
        // no stale board (with stale InputHandler/event bindings) can ever survive into the next save.
        if (_bundle != null)
        {
            _logger.LogDebug("Disposing cached Bellhome board and Addressables scene handle on ReturnToMainMenu.");
            ReleaseCachedBundle();
        }
    }

    private void ReleaseCachedBundle()
    {
        UnsubscribeBoardEvents();

        if (_bundle != null)
        {
            _bundle.Dispose();
            _bundle = null;
        }

        _cachedPane = null;

        // Clear any references in the static override cache pointing to objects we just destroyed.
        if (SpawnedIconOverridesField?.GetValue(null) is IDictionary overrides)
        {
            overrides.Clear();
        }
    }

    private void OnNextSceneWillActivate()
    {
        if (_state is BoardState.Opening or BoardState.Open or BoardState.Closing)
        {
            ForceResetOnInterruption();
        }
    }

    private void OnRefreshLanguageText()
    {
        if (_bundle == null || _bundle.Board == null || HeadingMapField == null)
        {
            return;
        }

        if (HeadingMapField.GetValue(_bundle.Board) is not Dictionary<ICollectionViewBoardSection, Transform> headingMap)
        {
            return;
        }

        foreach (KeyValuePair<ICollectionViewBoardSection, Transform> entry in headingMap)
        {
            if (entry.Key == null || entry.Value == null)
            {
                continue;
            }

            TMP_Text? text = entry.Value.GetComponent<TMP_Text>();
            if (text != null)
            {
                text.text = entry.Key.GetHeading();
            }
        }
    }

    private static bool IsNewItemsRoutineRunning(CollectionViewBoard board)
    {
        return NewItemsAppearRoutineField?.GetValue(board) != null;
    }

    private static bool IsHeroControlRelinquished(HeroController hc)
    {
        return HeroControlRelinquishedField?.GetValue(hc) is true;
    }

    private static bool IsHeroAcceptingInput(HeroController hc)
    {
        return HeroAcceptingInputField?.GetValue(hc) is not false;
    }

    private static bool HasFinishedEnteringScene(GameManager gm)
    {
        return GmHasFinishedEnteringSceneField?.GetValue(gm) is not false;
    }

    private static bool IsInputHandlerAccepting(InputHandler ih)
    {
        return InputHandlerAcceptingInputField?.GetValue(ih) is not false;
    }

    private static int GetCurrentItemCount(CollectionViewBoard board)
    {
        if (CurrentItemListField?.GetValue(board) is ICollection list)
        {
            return list.Count;
        }

        return 1;
    }

    private static void SyncCachedHeadingVisibility(CollectionViewBoard board)
    {
        if (HeadingMapField?.GetValue(board) is not Dictionary<ICollectionViewBoardSection, Transform> headingMap)
        {
            return;
        }

        HashSet<ICollectionViewBoardSection> activeSections = new();
        if (CurrentItemListField?.GetValue(board) is List<ICollectionViewerItem> items
            && ReverseSectionMapField?.GetValue(board) is Dictionary<ICollectionViewerItem, ICollectionViewBoardSection> reverseMap)
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (reverseMap.TryGetValue(items[i], out ICollectionViewBoardSection section))
                {
                    activeSections.Add(section);
                }
            }
        }

        foreach (KeyValuePair<ICollectionViewBoardSection, Transform> entry in headingMap)
        {
            if (entry.Value != null)
            {
                entry.Value.gameObject.SetActive(activeSections.Contains(entry.Key));
            }
        }
    }

    private void LogBoardRefreshSummary(CollectionViewBoard board, PortableCollectionBoardOwner owner)
    {
        int totalItems = GetCurrentItemCount(board);
        int headingCount = HeadingMapField?.GetValue(board) is IDictionary headingMap ? headingMap.Count : -1;

        _logger.LogDebug(
            $"Refreshed portable board: sections={owner.Sections.Count}, items={totalItems}, cachedHeadings={headingCount}.");

        for (int i = 0; i < owner.Sections.Count; i++)
        {
            ICollectionViewBoardSection section = owner.Sections[i];
            int count = 0;
            bool active = section.IsActive;
            if (active)
            {
                section.CheckIsListActive(owner, !section.ShowEmptySlots, _ => count++);
            }

            string listInfo = section is PortableCollectionSection ps ? ps.DebugListInfo : section.GetType().Name;
            _logger.LogDebug(
                $"  Section[{i}] heading='{section.GetHeading()}', isActive={active}, showEmpty={section.ShowEmptySlots}, items={count}, {listInfo}");
        }
    }
}
