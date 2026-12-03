using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace OniFramework.Studio
{
    /// <summary>
    /// A Kanim Studio clone building's fill meter glides to each new level instead of snapping. Vanilla
    /// MeterController.SetPositionPercent sets the frame at
    /// once; every vanilla building keeps that snap. Attached only by KanimCloneLoop.OnSpawn.
    ///
    /// The building registers itself by its GameObject instance id. The SetPositionPercent prefix (Patch below) finds the
    /// meter's building through the meter's transform parent (the meter GameObject is a child of the building,
    /// see the MeterController constructor), with no GetComponent. Only the fill meter glides: its meter anim is "meter" or
    /// "meter_cb" (as FilteredStorage creates it); the logic meter and every other meter stay vanilla.
    /// The rule (first set snaps, sub-frame change snaps, else a 1.5 s eased glide) is MeterGlideRule.
    ///
    /// The component is disabled while idle and enabled only during a glide, so an idle clone costs nothing per frame.
    /// Update uses Time.unscaledDeltaTime so a glide still finishes while the game is paused, and sets the frame on the
    /// meter's KBatchedAnimController directly (never through MeterController, so the prefix is not re-entered).
    /// </summary>
    public sealed class KanimCloneMeterGlide : MonoBehaviour
    {
        private static readonly Dictionary<int, KanimCloneMeterGlide> Registry = new Dictionary<int, KanimCloneMeterGlide>();

        /// <summary>Clone buildings registered for the glide. The prefix returns to vanilla at once while this is 0.</summary>
        public static int LiveCount { get; private set; }

        private int key;
        private bool registered;
        private MeterController mc;
        private int frames;
        private MeterGlideRule.State state;

        private void Awake()
        {
            key = gameObject.GetInstanceID();
            Registry[key] = this;
            registered = true;
            LiveCount = Registry.Count;
            enabled = false;
        }

        private void OnDestroy()
        {
            if (registered)
            {
                KanimCloneMeterGlide cur;
                if (Registry.TryGetValue(key, out cur) && cur == this) Registry.Remove(key);
                registered = false;
                LiveCount = Registry.Count;
            }
            mc = null;
        }

        private void Update()
        {
            KBatchedAnimController k = mc != null ? mc.meterController : null;
            if (k == null)
            {
                state.Active = false;
                enabled = false;
                return;
            }
            float shown = MeterGlideRule.Advance(ref state, Time.unscaledDeltaTime);
            k.SetPositionPercent(mc.interpolateFunction(shown, frames));
            if (MeterGlideRule.Done(in state)) enabled = false;
        }

        /// <summary>
        /// Records a new level for meter m. Returns true when vanilla should set the frame now (first call for this meter,
        /// or a sub-frame change), false when a glide started or was retargeted.
        /// </summary>
        private bool Take(MeterController m, KBatchedAnimController k, float percent)
        {
            if (!ReferenceEquals(m, mc))
            {
                mc = m;
                state = default(MeterGlideRule.State);
            }
            frames = k.GetCurrentNumFrames();
            if (MeterGlideRule.Set(ref state, percent, frames))
            {
                enabled = true;
                return false;
            }
            enabled = false;
            return true;
        }

        /// <summary>
        /// The one patch: MeterController.SetPositionPercent. O(1) and allocation-free: a count test, a transform parent
        /// lookup, one dictionary probe and a string compare.
        /// </summary>
        [HarmonyPatch(typeof(MeterController), nameof(MeterController.SetPositionPercent))]
        private static class Patch
        {
            private static bool Prefix(MeterController __instance, float percent_full)
            {
                if (LiveCount == 0) return true;
                try
                {
                    KBatchedAnimController k = __instance.meterController;
                    if (k == null) return true;
                    string anim = k.initialAnim;
                    if (!string.Equals(anim, "meter", StringComparison.Ordinal)
                        && !string.Equals(anim, "meter_cb", StringComparison.Ordinal)) return true;
                    Transform parent = k.transform.parent;
                    if (parent == null) return true;
                    KanimCloneMeterGlide glide;
                    if (!Registry.TryGetValue(parent.gameObject.GetInstanceID(), out glide) || glide == null) return true;
                    return glide.Take(__instance, k, percent_full);
                }
                catch (Exception)
                {
                    return true;
                }
            }
        }
    }
}
