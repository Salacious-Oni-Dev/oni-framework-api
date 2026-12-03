using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// A colony with no Printing Pod (a LandedRocketSpec craft, LandedRocketSpec.ArrivalCell) gets no timelapse picture of its
	/// start world, so the camera stays where the player put it. Without this the camera jumps off the craft in the
	/// second the cycle-0 timelapse runs. The chain:
	/// - Timelapser.Update queues the start world's cycle-0 picture.
	/// - Timelapser.Render calls DebugHandler.SetTimelapseMode(true, start world), which sets the active world with
	///   ClusterManager.TimelapseModeOverrideActiveWorld and fires no world-change event.
	/// - For one frame, CameraController.ConstrainToWorld clamps the cabin's camera into the start world's bounds
	///   (maximumBounds.x minus the middle third's half-width at the current ortho size).
	/// - SetPostionAndOrtho and RenderAndPrint return on "No telepad present" before the camera restore, so the camera
	///   keeps the start world's clamp.
	/// Vanilla never meets this: every vanilla start world has a pod, and its picture restores the camera.
	///
	/// Both ways a start-world picture is asked for stop here, at the moment the picture would start, with vanilla's own
	/// abort test (Timelapser.SetPostionAndOrtho: the world IsStartWorld and GameUtil.GetTelepad is null):
	/// - SaveScreenshot (called by Update) drops every such world from worldsToScreenshot, and does nothing when none
	///   is left.
	/// - SaveColonyPreview (SaveLoader's save preview) does nothing.
	/// OnNewDay's queue is not the place: its first call comes from Timelapser.OnPrefabInit, during the game's setup,
	/// before the check can be made. SaveScreenshot runs only once the game has started.
	/// The picture could not be taken anyway, so nothing is lost; other worlds' pictures are untouched. Applied by the
	/// library's own OnLoad (LibraryMod, base.OnLoad), as WorldCameraClamp is; internal, so no consumer's PatchAll reaches it.
	/// </summary>
	internal static class NoPodTimelapse
	{
		/// <summary>Start-world pictures skipped, for the rigs.</summary>
		internal static int Skipped;

		private static bool NoPod(WorldContainer world)
		{
			return world != null && world.IsStartWorld && GameUtil.GetTelepad(world.id) == null;
		}

		private static bool StartWorldHasNoPod()
		{
			return ClusterManager.Instance != null && NoPod(ClusterManager.Instance.GetStartWorld());
		}

		[HarmonyPatch(typeof(Timelapser), "SaveScreenshot")]
		private static class Screenshot
		{
			private static bool Prefix(List<int> ___worldsToScreenshot, bool ___previewScreenshot)
			{
				if (___previewScreenshot || ___worldsToScreenshot == null || ClusterManager.Instance == null)
				{
					return true;
				}
				int dropped = ___worldsToScreenshot.RemoveAll(id => NoPod(ClusterManager.Instance.GetWorld(id)));
				if (dropped > 0)
				{
					Skipped += dropped;
					Debug.Log("[OniFramework] timelapse: the start world has no Printing Pod; its picture is skipped so the camera stays put ("
						+ ___worldsToScreenshot.Count + " other picture(s) left)");
				}
				return ___worldsToScreenshot.Count > 0;
			}
		}

		[HarmonyPatch(typeof(Timelapser), nameof(Timelapser.SaveColonyPreview))]
		private static class Preview
		{
			private static bool Prefix()
			{
				if (!StartWorldHasNoPod())
				{
					return true;
				}
				Skipped++;
				Debug.Log("[OniFramework] timelapse: the start world has no Printing Pod; the save preview picture is skipped");
				return false;
			}
		}
	}
}
