using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using TeamCherry.Localization;
using UnityEngine;

namespace BellhomeInventoryUI;

/// <summary>
/// Attached to the DontDestroyOnLoad board host so Unity's native asset GC
/// (Resources.UnloadUnusedAssets) sees strong references to all pinned ScriptableObjects
/// and never unloads them across scene transitions.
/// </summary>
internal sealed class PersistentAssetAnchor : MonoBehaviour
{
    public List<UnityEngine.Object> PinnedAssets = new();
    public List<UnityEngine.Object> ClonedAssetsToDestroy = new();

    private void OnDestroy()
    {
        for (int i = 0; i < ClonedAssetsToDestroy.Count; i++)
        {
            if (ClonedAssetsToDestroy[i] != null)
            {
                UnityEngine.Object.Destroy(ClonedAssetsToDestroy[i]);
            }
        }

        ClonedAssetsToDestroy.Clear();
        PinnedAssets.Clear();
    }
}

/// <summary>
/// Wraps a detached vanilla CollectionViewerDesk.Section (plain C# object, not a MonoBehaviour)
/// with all scene-bound GameObject references cleared and its List ScriptableObject cloned &amp;
/// pinned so leaving Belltown_Room_Spare (AssetBundle.Unload / Resources.UnloadUnusedAssets)
/// never nulls out Relic Dealer List or Librarian List.
/// </summary>
internal sealed class PortableCollectionSection : ICollectionViewBoardSection
{
    private static readonly MethodInfo? MemberwiseCloneMethod =
        AccessTools.Method(typeof(object), nameof(MemberwiseClone));

    private readonly ICollectionViewBoardSection _inner;
    private readonly NamedScriptableObjectListDummy? _list;
    private readonly string _unlockSaveBool;
    private readonly Func<bool> _alwaysShowAllSections;
    private readonly Func<bool> _allowRemoteMementoDeposit;

    public PortableCollectionSection(
        ICollectionViewBoardSection vanillaSection,
        PersistentAssetAnchor assetAnchor,
        Func<bool> alwaysShowAllSections,
        Func<bool> allowRemoteMementoDeposit)
    {
        if (vanillaSection == null)
        {
            throw new ArgumentNullException(nameof(vanillaSection));
        }

        // Shallow-clone the plain C# Section object so we never mutate a live
        // CollectionViewerDesk if extraction runs while the player is inside Belltown_Room_Spare.
        ICollectionViewBoardSection detached =
            MemberwiseCloneMethod?.Invoke(vanillaSection, null) as ICollectionViewBoardSection
            ?? vanillaSection;

        _inner = detached;
        _alwaysShowAllSections = alwaysShowAllSections;
        _allowRemoteMementoDeposit = allowRemoteMementoDeposit;

        Type sectionType = detached.GetType();

        // Clear DisplayObjects so no references to destroyed Bellhome scene GameObjects remain.
        FieldInfo? displayObjectsField = AccessTools.Field(sectionType, "DisplayObjects");
        if (displayObjectsField != null && displayObjectsField.FieldType == typeof(GameObject[]))
        {
            displayObjectsField.SetValue(detached, Array.Empty<GameObject>());
        }

        // Give the cloned section its own temp dictionary if present.
        FieldInfo? tempDictField = AccessTools.Field(sectionType, "tempDict");
        if (tempDictField != null && tempDictField.FieldType == typeof(Dictionary<object, object>))
        {
            tempDictField.SetValue(detached, new Dictionary<object, object>());
        }

        // Clone the Section's List ScriptableObject into an independent in-memory instance and pin it
        // on our DontDestroyOnLoad MonoBehaviour so neither Bellhome's AssetBundle.Unload(true) nor
        // Resources.UnloadUnusedAssets() can destroy Relic Dealer List / Librarian List after leaving Bellhome.
        FieldInfo? listField = AccessTools.Field(sectionType, "List");
        if (listField != null && listField.GetValue(detached) is NamedScriptableObjectListDummy sourceList)
        {
            NamedScriptableObjectListDummy clonedList = UnityEngine.Object.Instantiate(sourceList);
            clonedList.name = sourceList.name;
            clonedList.hideFlags |= HideFlags.DontUnloadUnusedAsset;

            listField.SetValue(detached, clonedList);
            _list = clonedList;

            assetAnchor.PinnedAssets.Add(clonedList);
            assetAnchor.ClonedAssetsToDestroy.Add(clonedList);

            if (clonedList is IEnumerable enumerable)
            {
                foreach (object? elem in enumerable)
                {
                    if (elem is UnityEngine.Object uObj && uObj != null)
                    {
                        assetAnchor.PinnedAssets.Add(uObj);
                    }
                }
            }
        }

        FieldInfo? unlockItemField = AccessTools.Field(sectionType, "UnlockItem");
        if (unlockItemField != null && unlockItemField.GetValue(detached) is UnityEngine.Object unlockItem && unlockItem != null)
        {
            assetAnchor.PinnedAssets.Add(unlockItem);
        }

        FieldInfo? unlockBoolField = AccessTools.Field(sectionType, "UnlockSaveBool");
        _unlockSaveBool = unlockBoolField?.GetValue(detached) as string ?? string.Empty;
    }

    public bool IsMementoSection => _list is CollectableItemMementoList;

    public string DebugListInfo =>
        $"{(_list != null ? $"{_list.GetType().Name}({_list.name})" : "null")}, unlockBool='{_unlockSaveBool}'";

    public bool IsActive
    {
        get
        {
            if (_alwaysShowAllSections())
            {
                return true;
            }

            if (_inner.IsActive)
            {
                return true;
            }

            // Allow viewing/depositing Mementos on the go even before visiting Bellhome once,
            // as long as the player already owns or has deposited at least one Memento.
            if (IsMementoSection && _allowRemoteMementoDeposit() && HasAnyOwnedOrDepositedMemento())
            {
                return true;
            }

            return false;
        }
    }

    public bool ShowEmptySlots => _inner.ShowEmptySlots;

    public CollectionViewBoardItem.NotchTypes NotchType => _inner.NotchType;

    public LocalisedString GetHeading() => _inner.GetHeading();

    public bool CheckIsListActive(
        ICollectionViewBoardOwner owner,
        bool checkVisible,
        Action<ICollectionViewerItem> addFunc)
    {
        return _inner.CheckIsListActive(owner, checkVisible, addFunc);
    }

    private bool HasAnyOwnedOrDepositedMemento()
    {
        PlayerData? pd = PlayerData.instance;
        if (pd == null)
        {
            return false;
        }

        if (pd.HasAnyMemento)
        {
            return true;
        }

        if (pd.MementosDeposited != null)
        {
            foreach (KeyValuePair<string, BasicCollectionBoardData.Data> entry in pd.MementosDeposited.Enumerate())
            {
                if (entry.Value.IsDeposited)
                {
                    return true;
                }
            }
        }

        if (_list is ICollectionViewerItemList itemList)
        {
            foreach (ICollectionViewerItem item in itemList.GetCollectionViewerItems())
            {
                if (item is CollectableItemMemento memento && memento.CollectedAmount > 0)
                {
                    return true;
                }
            }
        }

        return false;
    }
}

/// <summary>
/// Persistent replacement for Bellhome's CollectionViewerDesk (ICollectionViewBoardOwner).
/// Supports viewing all unlocked Bellhome collections anywhere and depositing newly acquired
/// Mementos remotely with the vanilla CollectionViewBoard appear animation.
/// </summary>
internal sealed class PortableCollectionBoardOwner : ICollectionViewBoardOwner
{
    private readonly List<ICollectionViewBoardSection> _sections;
    private readonly Func<bool> _allowRemoteMementoDeposit;
    private readonly ManualLogSource _logger;

    public PortableCollectionBoardOwner(
        IEnumerable<ICollectionViewBoardSection> sections,
        Func<bool> allowRemoteMementoDeposit,
        ManualLogSource logger)
    {
        _sections = new List<ICollectionViewBoardSection>(sections);
        _allowRemoteMementoDeposit = allowRemoteMementoDeposit;
        _logger = logger;
    }

    public IReadOnlyList<ICollectionViewBoardSection> Sections => _sections;

    // Gramaphone relies on Bellhome's physical CollectionGramaphone + audio mixer snapshots;
    // keep disabled in portable mode so BGM/atmos in other scenes is never disrupted.
    public bool HasGramaphone => false;

    public CollectableRelic? GetPlayingRelic() => null;

    public void StopPlayingRelic() { }

    public void PlayOnGramaphone(CollectableRelic relic) { }

    public bool IsValidItemType(ICollectionViewerItem? item)
    {
        return item != null;
    }

    public bool IsItemNew(ICollectionViewerItem? item)
    {
        if (!_allowRemoteMementoDeposit())
        {
            return false;
        }

        if (item is not CollectableItemMemento memento)
        {
            return false;
        }

        PlayerData? pd = PlayerData.instance;
        if (pd == null || pd.MementosDeposited == null)
        {
            return false;
        }

        if (pd.MementosDeposited.GetData(memento.name).IsDeposited)
        {
            return false;
        }

        return memento.CanDeposit && memento.CollectedAmount > 0;
    }

    public void DoNewItemDeposit(string itemName)
    {
        if (!_allowRemoteMementoDeposit() || string.IsNullOrEmpty(itemName))
        {
            return;
        }

        PlayerData? pd = PlayerData.instance;
        if (pd == null || pd.MementosDeposited == null)
        {
            return;
        }

        CollectableItem? item = CollectableItemManager.GetItemByName(itemName);
        if (item is not CollectableItemMemento memento)
        {
            _logger.LogWarning($"Skipped remote deposit for non-memento item '{itemName}'.");
            return;
        }

        BasicCollectionBoardData.Data data = pd.MementosDeposited.GetData(itemName);
        if (!data.IsDeposited)
        {
            data.IsDeposited = true;
            pd.MementosDeposited.SetData(itemName, data);
        }

        if (!pd.DeskPlacedMementoList)
        {
            pd.DeskPlacedMementoList = true;
        }

        if (memento.CollectedAmount > 0)
        {
            memento.Take(1, showCounter: false);
        }

        CollectableItemManager.IncrementVersion();
        _logger.LogInfo($"Remotely deposited memento '{itemName}' into Bellhome collection.");
    }
}
