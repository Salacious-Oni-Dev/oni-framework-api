using UnityEngine;

namespace OniFramework
{
	/// <summary>What the sun is doing to one cell, as <see cref="SunPathOverlay"/> paints it.</summary>
	public enum SunLightClass
	{
		/// <summary>No direct beam and no open sky: rock, a sealed room, or a world with no sun.</summary>
		Dark,

		/// <summary>In the direct beam.</summary>
		Lit,

		/// <summary>
		/// Open to the sky and out of the beam -- the case a vertical sunlight texture cannot show,
		/// and the reason this overlay exists.
		/// </summary>
		ShadedUnderSky
	}

	/// <summary>
	/// A debug overlay for <see cref="SunPath"/>: paints the sim's direct beam over every visible
	/// cell of the active world, and prints where its sun is.
	///
	/// WHY IT IS NEEDED. The beam the SimDLL walks along the sun (<c>kSetWorldSun</c>) is not handed
	/// to the renderer, and on purpose: the texture the game draws sunlight from is also the one
	/// vanilla's gameplay reads as "open to the sky" (telescopes, rocket placement,
	/// <c>Placeable</c>), so it stays vertical. That leaves the shade real in the physics and
	/// invisible on screen. This draws it.
	///
	/// WHAT IT TOUCHES: nothing. It reads <see cref="SunPath.BeamAt"/>, <c>Grid.ExposedToSunlight</c>
	/// and the overlay mode, and draws one point-filtered texture with IMGUI -- no Harmony patch, no
	/// write to game state. Shown while Klei's own Light overlay is open on a world the sim holds a
	/// sun for (the overlay whose subject this is), or whenever <see cref="ForceVisible"/> is set.
	///
	/// <code>
	/// yellow  direct beam; more opaque = more of the beam arrives
	/// blue    open sky, but out of the beam -- shade the vertical texture would call sunlit
	/// clear   neither
	/// </code>
	///
	/// Refreshed every <see cref="RefreshSeconds"/> of unscaled time rather than every frame: one
	/// native read of the sun and one copy of the beam per refresh, which is the same cadence the
	/// planetary sweep runs at, and a sun that turns 0.6 degrees a second does not move a lane in
	/// less.
	/// </summary>
	public sealed class SunPathOverlay : MonoBehaviour
	{
		/// <summary>How often the painted cells and the readout are rebuilt, seconds of unscaled time.</summary>
		public const float RefreshSeconds = 0.2f;

		/// <summary>Largest visible rectangle, in cells, that is painted. Past it the readout asks for a zoom.</summary>
		public const int MaxCells = 250000;

		/// <summary>Show whatever overlay is open -- for a rig that films itself.</summary>
		public static bool ForceVisible;

		private static GameObject host;

		private static readonly Color32 LitColour = new Color32(255, 214, 64, 0);
		private static readonly Color32 ShadedColour = new Color32(64, 128, 255, 110);
		private static readonly Color32 Clear = new Color32(0, 0, 0, 0);

		private Texture2D texture;
		private Color32[] pixels = new Color32[0];
		private int texMinX;
		private int texMinY;
		private int texWidth;
		private int texHeight;
		private bool painted;
		private float nextRefresh;
		private string readout = string.Empty;
		private GUIStyle style;

		/// <summary>Whether the overlay is being shown this frame.</summary>
		public static bool IsShowing { get; private set; }

		/// <summary>Rebuilds since install. A rig asserts this moves before trusting the counts below.</summary>
		public static long Refreshes { get; private set; }

		/// <summary>Cells painted <see cref="SunLightClass.Lit"/> at the last rebuild.</summary>
		public static int LastLitCells { get; private set; }

		/// <summary>Cells painted <see cref="SunLightClass.ShadedUnderSky"/> at the last rebuild.</summary>
		public static int LastShadedCells { get; private set; }

		/// <summary>The visible rectangle the last rebuild painted, and the camera it came from.</summary>
		public static string LastRect { get; private set; }

		/// <summary>
		/// Creates the overlay once, on an object that survives scene loads. Idempotent. Draws nothing
		/// until a world has a sun and the overlay is asked for.
		/// </summary>
		public static void Install()
		{
			if (host != null)
			{
				return;
			}
			host = new GameObject("OniFramework.SunPathOverlay");
			DontDestroyOnLoad(host);
			host.AddComponent<SunPathOverlay>();
		}

		/// <summary>
		/// The class a cell is painted with, from the beam as of the last <see cref="SunPath.RefreshBeam"/>
		/// and the sky view as of now. Public so a rig checks the same function that paints.
		/// </summary>
		public static SunLightClass Classify(int cell)
		{
			if (!Grid.IsValidCell(cell))
			{
				return SunLightClass.Dark;
			}
			if (SunPath.BeamAt(cell) > 0)
			{
				return SunLightClass.Lit;
			}
			return Grid.ExposedToSunlight[cell] > 0 ? SunLightClass.ShadedUnderSky : SunLightClass.Dark;
		}

		private void Update()
		{
			WorldContainer world = ClusterManager.Instance != null ? ClusterManager.Instance.activeWorld : null;
			bool wanted = ForceVisible ||
				(OverlayScreen.Instance != null && OverlayScreen.Instance.GetMode() == OverlayModes.Light.ID);
			Camera camera = WorldCamera();
			IsShowing = wanted && world != null && Game.Instance != null && camera != null;
			if (!IsShowing || Time.unscaledTime < nextRefresh)
			{
				return;
			}
			nextRefresh = Time.unscaledTime + RefreshSeconds;
			Rebuild(world, camera);
		}

		/// <summary>
		/// The camera the world is drawn with: <c>CameraController.baseCamera</c>, Klei's own, which
		/// sets every other camera's orthographic size from itself. NOT <c>Camera.main</c> -- ONI runs
		/// eight cameras, and the first live run of this overlay, reading <c>Camera.main</c>, painted a
		/// rectangle that never held the open-sky cells a check two lines earlier had just found.
		/// </summary>
		private static Camera WorldCamera()
		{
			return CameraController.Instance != null ? CameraController.Instance.baseCamera : null;
		}

		private void Rebuild(WorldContainer world, Camera camera)
		{
			painted = false;
			int simIndex = PlanetaryEnvironment.SimWorldIndex(world);
			float dirX, dirY;
			if (!SunPath.TryReadSimDirection(simIndex, out dirX, out dirY))
			{
				readout = "[sun path] the sim holds no sun for this world -- nothing to paint";
				LastLitCells = 0;
				LastShadedCells = 0;
				Refreshes++;
				return;
			}
			SunPath.RefreshBeam();

			// The visible rectangle is Klei's own: CameraController.VisibleArea, the grid area every
			// visibility-driven system already reads, clamped to the grid with an exclusive max. It
			// is then clamped to this world, so a canvas paints only itself and a zoomed-out colony
			// is bounded by what is on screen. Deriving it here instead, through
			// ViewportToWorldPoint and Grid.PosToXY, was wrong: PosToXY goes through a cell index,
			// so an x past the grid's right edge wraps into the next row -- a camera showing
			// x -15..61 on a 48-wide canvas came back as x 0..13, and the overlay covered a third
			// of the screen.
			GridArea visible = CameraController.Instance.VisibleArea.CurrentArea;
			int minX = Mathf.Max(visible.Min.x, Mathf.Max(0, world.WorldOffset.x));
			int minY = Mathf.Max(visible.Min.y, Mathf.Max(0, world.WorldOffset.y));
			int maxX = Mathf.Min(visible.Max.x, Mathf.Min(Grid.WidthInCells, world.WorldOffset.x + world.WorldSize.x)) - 1;
			int maxY = Mathf.Min(visible.Max.y, Mathf.Min(Grid.HeightInCells, world.WorldOffset.y + world.WorldSize.y)) - 1;
			LastRect = string.Format("cells x {0}..{1}, y {2}..{3} from camera '{4}' (orthographic {5}, "
				+ "size {6:F1}, at {7:F1}, {8:F1}); world at {9}, {10} size {11} x {12}", minX, maxX, minY,
				maxY, camera.name, camera.orthographic, camera.orthographicSize, camera.transform.position.x,
				camera.transform.position.y, world.WorldOffset.x, world.WorldOffset.y, world.WorldSize.x,
				world.WorldSize.y);

			string sun;
			SunState state;
			if (SunPath.TryGetState(world, out state))
			{
				sun = string.Format(
					"[sun path] {0}: elevation {1:F1} deg, azimuth {2:F0} deg, sim direction ({3:F3}, {4:F3}); "
					+ "day {5:P1} of the cycle, sunrise {6:F3}, sunset {7:F3}, Ls {8:F0}",
					world.GetProperName(), state.ElevationDegrees, state.AzimuthDegrees, dirX, dirY,
					state.DayFraction, state.SunriseFraction, state.SunsetFraction,
					state.SolarLongitudeDegrees);
			}
			else
			{
				sun = string.Format("[sun path] {0}: sim direction ({1:F3}, {2:F3}), set directly (no orbit registered)",
					world.GetProperName(), dirX, dirY);
			}

			if (maxX < minX || maxY < minY)
			{
				readout = sun;
				LastLitCells = 0;
				LastShadedCells = 0;
				Refreshes++;
				return;
			}
			int width = maxX - minX + 1;
			int height = maxY - minY + 1;
			if ((long)width * height > MaxCells)
			{
				readout = sun + string.Format("\nzoom in to paint the beam ({0} cells visible, cap {1})",
					(long)width * height, MaxCells);
				LastLitCells = 0;
				LastShadedCells = 0;
				Refreshes++;
				return;
			}

			if (texture == null || texWidth != width || texHeight != height)
			{
				if (texture != null)
				{
					Destroy(texture);
				}
				texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
				texture.filterMode = FilterMode.Point;
				texture.wrapMode = TextureWrapMode.Clamp;
				pixels = new Color32[width * height];
			}
			texMinX = minX;
			texMinY = minY;
			texWidth = width;
			texHeight = height;

			int lit = 0;
			int shaded = 0;
			for (int y = minY; y <= maxY; y++)
			{
				int row = (y - minY) * width;
				for (int x = minX; x <= maxX; x++)
				{
					int cell = Grid.XYToCell(x, y);
					Color32 colour = Clear;
					switch (Classify(cell))
					{
						case SunLightClass.Lit:
							colour = LitColour;
							colour.a = (byte)(40 + 150 * SunPath.BeamAt(cell) / 255);
							lit++;
							break;
						case SunLightClass.ShadedUnderSky:
							colour = ShadedColour;
							shaded++;
							break;
					}
					pixels[row + (x - minX)] = colour;
				}
			}
			texture.SetPixels32(pixels);
			texture.Apply(false);
			painted = true;
			LastLitCells = lit;
			LastShadedCells = shaded;
			Refreshes++;
			readout = sun + string.Format(
				"\n{0} cells in the beam (yellow), {1} open to the sky but in shade (blue)", lit, shaded);
		}

		private void OnGUI()
		{
			if (!IsShowing || Event.current.type != EventType.Repaint)
			{
				return;
			}
			Camera camera = WorldCamera();
			if (camera == null)
			{
				return;
			}
			if (painted && texture != null)
			{
				float size = Grid.CellSizeInMeters;
				Vector3 low = camera.WorldToScreenPoint(new Vector3(texMinX * size, texMinY * size, 0f));
				Vector3 high = camera.WorldToScreenPoint(
					new Vector3((texMinX + texWidth) * size, (texMinY + texHeight) * size, 0f));
				GUI.DrawTexture(new Rect(low.x, Screen.height - high.y, high.x - low.x, high.y - low.y),
					texture, ScaleMode.StretchToFill, true);
			}
			if (style == null)
			{
				Texture2D background = new Texture2D(1, 1);
				background.SetPixel(0, 0, new Color(0f, 0f, 0f, 0.6f));
				background.Apply();
				style = new GUIStyle(GUI.skin.label);
				style.fontSize = 12;
				style.normal.textColor = Color.white;
				style.normal.background = background;
			}
			GUI.Label(new Rect(16f, 64f, 960f, 40f), readout, style);
		}
	}
}
