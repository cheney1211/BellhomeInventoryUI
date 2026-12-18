using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace BellhomeInventoryUI;

/// <summary>
/// 1. Prevents side effects while temporarily loading Belltown_Room_Spare in the background.
/// 2. Blocks opening the vanilla Inventory while the portable Bellhome board is open
///    WITHOUT calling GameManager.SetIsInventoryOpen(true) (which pauses Time.timeScale to 0
///    and freezes CollectionViewBoard's scaled-time open/close/scroll animations).
/// </summary>
internal static class SceneIsolationPatches
{
    internal const string BellhomeSceneName = "Belltown_Room_Spare";

    internal static bool IsExtractingBellhome { get; set; }

    internal static bool IsPortableBoardOpen { get; set; }

    internal static event Action? ReturningToMainMenu;

    internal static bool ShouldSuppress(Component? component)
    {
        return IsExtractingBellhome
            && component != null
            && component.gameObject.scene.name == BellhomeSceneName;
    }

    [HarmonyPatch]
    private static class VoidLifecyclePatches
    {
        private static readonly (Type TargetType, string[] MethodNames)[] SuppressedTargets =
        [
            (typeof(CustomSceneManager), ["Awake", "OnEnable", "Start", "OnSceneInit", "OnDestroy"]),
            (typeof(CollectionGramaphone), ["Awake", "OnDestroy"]),
            (typeof(CollectionViewerDesk), ["Awake", "Start", "OnDestroy"]),
            (typeof(CameraLockArea), ["Awake", "OnEnable", "OnDestroy"]),
            (typeof(SceneAdditiveLoadConditional), ["OnEnable", "Start", "OnDisable"]),
            (typeof(ScenePreloader), ["Start"]),
            // Also keep the temporary Bellhome board pristine before cloning so it does not
            // pre-spawn duplicate cursors or run Awake/Start inside the temporary scene.
            (typeof(CollectionViewBoard), ["Awake"]),
            (typeof(InventoryPaneStandalone), ["Awake", "OnEnable", "Start"]),
            (typeof(InventoryPaneInput), ["Awake", "OnEnable", "Start"]),
            (typeof(InventoryItemGrid), ["Awake", "Start"]),
            (typeof(ScrollView), ["OnEnable", "Start"])
        ];

        [HarmonyTargetMethods]
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach ((Type targetType, string[] methodNames) in SuppressedTargets)
            {
                foreach (string methodName in methodNames)
                {
                    MethodInfo? method = AccessTools.Method(targetType, methodName);
                    if (method != null)
                    {
                        yield return method;
                    }
                }
            }
        }

        [HarmonyPrefix]
        private static bool SuppressTempBellhomeLifecycle(Component __instance)
        {
            return !ShouldSuppress(__instance);
        }
    }

    [HarmonyPatch(typeof(CollectionGramaphone), "Start")]
    private static class GramaphoneStartPatch
    {
        [HarmonyPrefix]
        private static bool SuppressGramaphoneStart(CollectionGramaphone __instance, ref IEnumerator __result)
        {
            if (!ShouldSuppress(__instance))
            {
                return true;
            }

            __result = EmptyCoroutine();
            return false;
        }

        private static IEnumerator EmptyCoroutine()
        {
            yield break;
        }
    }

    [HarmonyPatch(typeof(HeroController), nameof(HeroController.CanOpenInventory))]
    private static class BlockVanillaInventoryWhileBoardOpenPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(ref bool __result)
        {
            if (!IsPortableBoardOpen)
            {
                return true;
            }

            __result = false;
            return false;
        }
    }

    [HarmonyPatch]
    private static class BlockBenchStandUpInputsWhileBoardOpenPatch
    {
        private static readonly (string TypeName, string MethodName)[] ActionTargets =
        [
            ("HutongGames.PlayMaker.Actions.ListenForDown", "CheckForInput"),
            ("HutongGames.PlayMaker.Actions.ListenForUp", "CheckForInput"),
            ("HutongGames.PlayMaker.Actions.ListenForLeft", "CheckForInput"),
            ("HutongGames.PlayMaker.Actions.ListenForRight", "CheckForInput"),
            ("HutongGames.PlayMaker.Actions.ListenForJump", "CheckInput")
        ];

        [HarmonyTargetMethods]
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach ((string typeName, string methodName) in ActionTargets)
            {
                Type? actionType = AccessTools.TypeByName(typeName);
                MethodInfo? method = actionType != null ? AccessTools.Method(actionType, methodName) : null;
                if (method != null)
                {
                    yield return method;
                }
            }
        }

        [HarmonyPrefix]
        private static bool Prefix()
        {
            return !IsPortableBoardOpen;
        }
    }

    [HarmonyPatch]
    private static class ReturnToMainMenuCleanupPatches
    {
        [HarmonyTargetMethods]
        private static IEnumerable<MethodBase> TargetMethods()
        {
            MethodInfo? m1 = AccessTools.Method(typeof(GameManager), nameof(GameManager.ReturnToMainMenu));
            if (m1 != null)
            {
                yield return m1;
            }

            MethodInfo? m2 = AccessTools.Method(typeof(GameManager), nameof(GameManager.ReturnToMainMenuNoSave));
            if (m2 != null)
            {
                yield return m2;
            }

            MethodInfo? m3 = AccessTools.Method(typeof(GameManager), nameof(GameManager.EmergencyReturnToMenu));
            if (m3 != null)
            {
                yield return m3;
            }
        }

        [HarmonyPrefix]
        private static void Prefix()
        {
            ReturningToMainMenu?.Invoke();
        }
    }
}
