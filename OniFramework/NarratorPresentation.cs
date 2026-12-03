using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace OniFramework
{
    // A presentation lease, independent of the closing verdict remaining on screen.
    internal static class NarratorPresentation
    {
        internal static bool Held { get; private set; }
        internal static bool Recording => DemoNarrator.RecorderStatusHook != null &&
            DemoNarrator.RecorderStatusHook().IsRecording;
        private static bool installed, sawRecording;
        private static Game game;
        private static readonly Dictionary<CanvasGroup, float> canvases = new Dictionary<CanvasGroup, float>();
        private static readonly Dictionary<GameObject, bool> visuals = new Dictionary<GameObject, bool>();
        private static readonly List<InterfaceTool> tools = new List<InterfaceTool>();
        private static readonly Dictionary<Behaviour, bool> behaviours = new Dictionary<Behaviour, bool>();
        private static readonly Dictionary<KBatchedAnimController, Color> highlights = new Dictionary<KBatchedAnimController, Color>();
        private static readonly HashSet<HoverTextDrawer> drawers = new HashSet<HoverTextDrawer>();
        private static readonly System.Reflection.FieldInfo virtualCamera = AccessTools.Field(typeof(UnityEngine.EventSystems.VirtualInputModule), "VCcam");

        internal static void Acquire()
        {
            if (Held) return;
            if (!installed)
            {
                var harmony = new Harmony("OniFramework.NarratorPresentation");
                Patch(harmony, typeof(HoverTextDrawer), "SetEnabled", nameof(DrawerEnabled), true);
                Patch(harmony, typeof(HoverTextDrawer), "EndDrawing", nameof(DrawerFinished));
                Patch(harmony, typeof(InterfaceTool), "OnFocus", nameof(ToolVisual));
                Patch(harmony, typeof(InterfaceTool), "LateUpdate", nameof(ToolVisual));
                Patch(harmony, typeof(CellSelectionObject), "Update", nameof(CellVisual));
                Patch(harmony, typeof(KSelectable), "Hover", nameof(Hover), true);
                Patch(harmony, typeof(UnityEngine.EventSystems.VirtualInputModule), "UpdateModule", nameof(VirtualCursor));
                Patch(harmony, typeof(DebugHandler), "UpdateUI", nameof(Hud));
                installed = true;
            }
            Held = true;
            game = Game.Instance;
            sawRecording = Recording;
            Hud();
            // Capture existing visuals once; subsequent tools are discovered at their own update sites.
            foreach (var tool in UnityEngine.Object.FindObjectsByType<InterfaceTool>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                tools.Add(tool);
                ToolVisual(tool);
                var hovered = tool.hover;
                if (hovered != null) SuppressHover(hovered, true);
            }
            foreach (var cell in UnityEngine.Object.FindObjectsByType<CellSelectionObject>(FindObjectsInactive.Include, FindObjectsSortMode.None)) CellVisual(cell);
            foreach (var module in UnityEngine.Object.FindObjectsByType<UnityEngine.EventSystems.VirtualInputModule>(FindObjectsInactive.Include, FindObjectsSortMode.None)) VirtualCursor(module);
            if (HoverTextScreen.Instance != null) DrawerFinished(HoverTextScreen.Instance.drawer);
        }
        private static void Patch(Harmony harmony, Type type, string method, string callback, bool prefix = false)
        {
            var original = AccessTools.DeclaredMethod(type, method);
            if (original == null) throw new MissingMethodException(type.FullName, method);
            var patch = new HarmonyMethod(typeof(NarratorPresentation), callback);
            harmony.Patch(original, prefix: prefix ? patch : null, postfix: prefix ? null : patch);
        }
        internal static void Tick()
        {
            if (!Held) return;
            bool recording = Recording;
            // A world switch keeps the lease: narrated takes move the camera between worlds
            // (MarsDescent, ExcavateRig) and the owner's lifetime is "until recording stops".
            if (Game.Instance != game || game == null || (sawRecording && !recording)) { Release(); return; }
            sawRecording |= recording;
            foreach (var item in visuals) if (item.Key != null && item.Key.activeSelf) item.Key.SetActive(false);
            foreach (var item in behaviours) if (item.Key != null) item.Key.enabled = false;
            Hud();
        }
        internal static void Release()
        {
            if (!Held) return;
            Held = false;
            foreach (var item in canvases) if (item.Key != null) item.Key.alpha = item.Value;
            foreach (var item in visuals) if (item.Key != null) item.Key.SetActive(item.Value);
            foreach (var item in behaviours) if (item.Key != null) item.Key.enabled = item.Value;
            foreach (var tool in tools)
            {
                if (tool == null) continue;
                var hovered = tool.hover;
                if (hovered == null) continue;
                var anim = hovered.GetComponent<KBatchedAnimController>();
                // Reapply vanilla hover for the current target, never resurrect an old target's tint.
                hovered.Hover(false);
                if (anim != null && highlights.TryGetValue(anim, out Color prior)) anim.HighlightColour = prior;
            }
            canvases.Clear(); behaviours.Clear(); highlights.Clear(); drawers.Clear(); visuals.Clear(); tools.Clear();
            DemoNarrator.ClearHover();
        }
        private static void Hide(GameObject obj)
        {
            if (obj == null) return;
            if (!visuals.ContainsKey(obj)) visuals.Add(obj, obj.activeSelf);
            if (obj.activeSelf) obj.SetActive(false);
        }
        private static void ToolVisual(InterfaceTool __instance)
        {
            if (!Held) return;
            if (!tools.Contains(__instance)) tools.Add(__instance);
            Hide(__instance.visualizer);
        }
        private static void CellVisual(CellSelectionObject __instance)
        {
            if (Held) Hide(__instance.SelectedDisplaySprite);
        }
        private static bool Hover(KSelectable __instance)
        {
            if (!Held) return true;
            SuppressHover(__instance, false);
            return false;
        }
        private static void SuppressHover(KSelectable selectable, bool existing)
        {
            var anim = selectable.GetComponent<KBatchedAnimController>();
            if (anim == null) return;
            if (!highlights.ContainsKey(anim)) highlights.Add(anim, existing ? anim.HighlightColour : KSelectable.hoverColor);
            anim.HighlightColour = Color.clear;
        }
        private static void VirtualCursor(UnityEngine.EventSystems.VirtualInputModule __instance)
        {
            if (!Held) return;
            var camera = virtualCamera.GetValue(__instance) as Camera;
            if (camera == null) return;
            if (!behaviours.ContainsKey(camera)) behaviours.Add(camera, camera.enabled);
            camera.enabled = false;
        }
        private static void DrawerEnabled(HoverTextDrawer __instance, ref bool enabled)
        {
            if (!Held) return;
            CaptureDrawer(__instance);
            enabled = false;
        }
        private static void DrawerFinished(HoverTextDrawer __instance)
        {
            if (!Held) return;
            CaptureDrawer(__instance);
            __instance.SetEnabled(false);
        }
        private static void CaptureDrawer(HoverTextDrawer drawer)
        {
            if (!drawers.Add(drawer)) return;
            foreach (string name in new[] { "shadowBars", "textWidgets", "iconWidgets", "selectBorders" })
            {
                object pool = AccessTools.Field(typeof(HoverTextDrawer), name).GetValue(drawer);
                var root = (RectTransform)AccessTools.Field(pool.GetType(), "root").GetValue(pool);
                HideCanvas(root.gameObject);
            }
        }
        private static void Hud()
        {
            if (!Held || GameScreenManager.Instance == null) return;
            var manager = GameScreenManager.Instance;
            HideCanvas(manager.ssHoverTextCanvas);
            HideCanvas(manager.ssCameraCanvas);
            HideCanvas(manager.ssOverlayCanvas);
            HideCanvas(manager.worldSpaceCanvas);
            HideCanvas(manager.screenshotModeCanvas);
        }
        private static void HideCanvas(GameObject obj)
        {
            if (obj == null) return;
            var group = obj.GetComponent<CanvasGroup>();
            if (group == null) return;
            if (!canvases.ContainsKey(group)) canvases.Add(group, group.alpha);
            group.alpha = 0;
        }
    }
}
