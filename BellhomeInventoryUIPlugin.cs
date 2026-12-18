using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace BellhomeInventoryUI;

[BepInAutoPlugin(id: "io.github.cheney1211.bellhomeinventoryui")]
public partial class BellhomeInventoryUIPlugin : BaseUnityPlugin
{
    private Harmony? _harmony;

    internal static ConfigEntry<KeyboardShortcut> ToggleBoardKey { get; private set; } = null!;
    internal static ConfigEntry<bool> RequireBellhomeUnlock { get; private set; } = null!;
    internal static ConfigEntry<bool> AllowRemoteMementoDeposit { get; private set; } = null!;
    internal static ConfigEntry<bool> AlwaysShowAllSections { get; private set; } = null!;

    private void Awake()
    {
        ToggleBoardKey = Config.Bind(
            "Controls",
            "ToggleCollectionBoard",
            new KeyboardShortcut(KeyCode.F1),
            "Shortcut key to open the Bellhome Collection View Board from any scene (use the game's Cancel key to close).");

        RequireBellhomeUnlock = Config.Bind(
            "Gameplay",
            "RequireBellhomeUnlock",
            true,
            "When enabled, the portable Collection View Board can only be opened after unlocking Bellhome and opening the Collection View Board in Bellhome at least once.");

        AllowRemoteMementoDeposit = Config.Bind(
            "Gameplay",
            "AllowRemoteMementoDeposit",
            true,
            "When enabled, opening the portable Collection View Board automatically deposits newly acquired Mementos with the vanilla unlock animation.");

        AlwaysShowAllSections = Config.Bind(
            "Gameplay",
            "AlwaysShowAllSections",
            false,
            "When enabled, displays all Bellhome collection sections even before unlocking their desk furnishings in Bellhome.");

        _harmony = new Harmony(Id);
        _harmony.PatchAll(typeof(BellhomeInventoryUIPlugin).Assembly);

        PortableBoardController controller = gameObject.AddComponent<PortableBoardController>();
        controller.Initialize(
            Logger,
            ToggleBoardKey,
            RequireBellhomeUnlock,
            AlwaysShowAllSections,
            AllowRemoteMementoDeposit);

        Logger.LogInfo($"Plugin {Name} ({Id}) has loaded! Press {ToggleBoardKey.Value} in-game to open the Bellhome Collection View Board.");
    }

    private void OnDestroy()
    {
        _harmony?.UnpatchSelf();
        _harmony = null;
    }
}
