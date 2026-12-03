using HarmonyLib;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// The camera shake in a narrow world, such as Mod 6's lander. Its cause is vanilla's world clamp,
	/// CameraController.ConstrainToWorld (Klei's CameraController), which has two faults:
	/// - It runs only while the view's middle third fits the world's Width x Height, but it clamps to
	///   minimumBounds..maximumBounds, which is one cell narrower (maximumBounds = offset + size - 1
	///   in WorldContainer).
	/// - Its right/top pass reuses the ray it computed before the left/bottom pass moved the camera.
	/// While the middle third is wider than the bounds span but no wider than the world (on the lander, 21 cells
	/// wide: 20 &lt; w &lt;= 21 m, ortho ~16.6-17.4 at 16:9), the two passes push the camera back and forth by up to
	/// one cell, every frame. Vanilla never gets there: its interiors are 32 wide (ROCKETRY)
	/// and its zoom-out cap is 20.
	///
	/// After vanilla's clamp has run, this centres the view on the bounds on any axis where the middle third is wider
	/// than the bounds span. A centred view is a fixed point of vanilla's two passes, so the camera holds still.
	/// It acts only where vanilla's own clamp acted (same loading / free-camera / Width x Height gate) and never
	/// outside that band, so every other zoom behaves as vanilla. Priority.First, so any other mod's postfix on the clamp
	/// (Mod 6's CameraShakeProbe) reads the result. Attributed: the library's own OnLoad (LibraryMod, base.OnLoad) applies
	/// it once; it is internal, so no consumer's PatchAll reaches it.
	/// </summary>
	[HarmonyPatch(typeof(CameraController), "ConstrainToWorld")]
	[HarmonyPriority(Priority.First)]
	internal static class WorldCameraClamp
	{
		/// <summary>Frames this centred an axis, for the rigs.</summary>
		internal static int Centred;

		private static void Postfix(CameraController __instance)
		{
			if ((Game.Instance != null && Game.Instance.IsLoading()) || __instance.FreeCameraEnabled
				|| ClusterManager.Instance == null)
			{
				return;
			}
			WorldContainer world = ClusterManager.Instance.activeWorld;
			Camera cam = Camera.main;
			if (world == null || cam == null)
			{
				return;
			}
			Ray lo = cam.ViewportPointToRay(Vector3.zero + Vector3.one * 0.33f);
			Ray hi = cam.ViewportPointToRay(Vector3.one - Vector3.one * 0.33f);
			Vector3 a = lo.GetPoint(Mathf.Abs(lo.origin.z / lo.direction.z));
			Vector3 b = hi.GetPoint(Mathf.Abs(hi.origin.z / hi.direction.z));
			Vector2 min = world.minimumBounds * Grid.CellSizeInMeters;
			Vector2 max = world.maximumBounds * Grid.CellSizeInMeters;
			Vector2 size = new Vector2(world.Width, world.Height) * Grid.CellSizeInMeters;
			float w = b.x - a.x, h = b.y - a.y;
			if (w > size.x || h > size.y)
			{
				return;
			}
			// Vanilla's y range is min.y * CellSizeInMeters .. max.y * 1.1; x is min.x .. max.x.
			float yLo = min.y * Grid.CellSizeInMeters, yHi = max.y * 1.1f;
			Vector3 pos = __instance.transform.GetPosition();
			bool moved = false;
			if (w > max.x - min.x)
			{
				pos.x += (min.x + max.x) / 2f - (a.x + b.x) / 2f;
				moved = true;
			}
			if (h > yHi - yLo)
			{
				pos.y += (yLo + yHi) / 2f - (a.y + b.y) / 2f;
				moved = true;
			}
			if (moved)
			{
				__instance.transform.SetPosition(pos);
				Centred++;
			}
		}
	}
}
