using System;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// SMOKE YOU CAN SEE: the sim's airborne particulate (<see cref="Particulate"/>), drawn as a haze
	/// over the world. The haze comes from the actual smoke, its gas makeup and its soot, and it
	/// plumes and lingers. The smoke system came from an idea by Kaz.
	///
	/// <b>THE HAZE IS THE SIM'S SMOKE, NOTHING ELSE.</b> Every cell's four particulate lanes are read
	/// from the frame the sim publishes each tick. How much there is sets the cell's opacity, as an
	/// optical depth (<c>1 - exp(-depth)</c>, so thin smoke is faint and thick smoke saturates at
	/// <see cref="MaxOpacity"/>); WHAT it is sets the colour -- soot near black, ash pale grey, dust
	/// tan, mixed by each lane's share of the depth. The sim already carries particulate with the gas
	/// and settles it out at each lane's half-life, so the haze rises with hot gas, drifts with a
	/// draught and lingers where the air is still. The shader (<c>OniFramework/Haze</c>) only breaks it
	/// into rolling, upward-drifting billows; it never draws smoke where the sim has none.
	///
	/// <b>COST.</b> Reading the field needs the particulate property published every tick
	/// (<see cref="SimExtCellProperties.Publish"/>; a copy of 16 bytes per cell inside the sim); this
	/// subscribes it on <see cref="Enable"/>. The managed side reads only the cells around the camera,
	/// into a texture one texel per cell, five times a second; two textures and a blend keep it
	/// moving smoothly between ticks.
	///
	/// Purely visual: it reads, writes nothing back, and draws no random numbers. Opt-in; needs a
	/// SimDLL with particulate (0.48) and the framework's shader bundle.
	/// </summary>
	public static class SmokeHaze
	{
		/// <summary>Kilograms of SOOT in one cell that make an optical depth of 1 (63 % of
		/// <see cref="MaxOpacity"/>). Soot is the darkest and finest, so the least of it shows.
		/// Default 0.0002 (0.2 g: the first live look, at 0.0015, showed a wood fire's
		/// soot as barely a tint).</summary>
		public static float SootKgPerDepth = 0.0002f;

		/// <summary>The same for ASH. Default 0.0006.</summary>
		public static float AshKgPerDepth = 0.0006f;

		/// <summary>The same for DUST. Default 0.001.</summary>
		public static float DustKgPerDepth = 0.001f;

		/// <summary>The same for the spare lane, a mod's own particulate. Default 0.0006.</summary>
		public static float SpareKgPerDepth = 0.0006f;

		/// <summary>The most a cell's smoke ever hides what is behind it, 0..1. Default 0.9.</summary>
		public static float MaxOpacity = 0.9f;

		/// <summary>Below this opacity a cell is drawn clear. Default 0.01.</summary>
		public static float MinOpacity = 0.01f;

		/// <summary>The colour of each lane's smoke.</summary>
		public static Color SootColor = new Color(0.07f, 0.07f, 0.08f),
			AshColor = new Color(0.62f, 0.61f, 0.58f),
			DustColor = new Color(0.58f, 0.48f, 0.34f),
			SpareColor = new Color(0.5f, 0.5f, 0.5f);

		private static bool enabled;
		private static bool shaderFailed;
		private static SmokeHazeRenderer renderer;
		private static long publishedAtTick = -1;

		/// <summary>Whether <see cref="Enable"/> has run.</summary>
		public static bool Enabled
		{
			get { return enabled; }
		}

		/// <summary>Cells with visible smoke in the last field read.</summary>
		public static int SmokyCells { get; internal set; }

		/// <summary>Start drawing smoke. Idempotent; call from a mod's OnLoad. Installs the per-tick
		/// binder.</summary>
		public static void Enable(HarmonyLib.Harmony harmony)
		{
			if (enabled)
			{
				return;
			}
			SimExtFrame.Install(harmony);
			SimExtFrame.Bound += OnBound;
			enabled = true;
		}

		private static void OnBound()
		{
			if (Game.Instance == null || !Particulate.Available)
			{
				return;
			}
			SimExtFrame.PublishedProperty field;
			if (!SimExtFrame.TryGetProperty(Particulate.PropertyName, out field))
			{
				// Publishing is queued and lands a tick or two later; a re-initialised sim forgets
				// it. Asked again only when it stays missing.
				if (publishedAtTick < 0 || SimExtFrame.TickId - publishedAtTick > 4)
				{
					SimExtCellProperties.Publish(Particulate.PropertyIndex, true);
					publishedAtTick = SimExtFrame.TickId;
				}
				return;
			}
			if (!field.IsCurrent || field.Arity != Particulate.Lanes || field.Stride != 4)
			{
				return;
			}
			if (renderer == null)
			{
				if (shaderFailed)
				{
					return;
				}
				Shader haze = ShaderBundles.LoadFramework("OniFramework/Haze");
				if (haze == null)
				{
					shaderFailed = true;
					FrameworkLog.Warn("SmokeHaze: the haze shader did not load (see the ShaderBundles "
						+ "line above); smoke will not be drawn until the game restarts.");
					return;
				}
				var go = new GameObject("OniFramework.SmokeHaze");
				renderer = go.AddComponent<SmokeHazeRenderer>();
				renderer.Init(haze);
			}
			renderer.Capture(field);
		}

		internal static void Forget(SmokeHazeRenderer r)
		{
			if (ReferenceEquals(renderer, r))
			{
				renderer = null;
				publishedAtTick = -1;
			}
		}

		// One cell's lanes -> its haze texel.
		internal static Color32 Texel(float soot, float ash, float dust, float spare)
		{
			float ds = soot > 0f ? soot / Mathf.Max(SootKgPerDepth, 1e-9f) : 0f;
			float da = ash > 0f ? ash / Mathf.Max(AshKgPerDepth, 1e-9f) : 0f;
			float dd = dust > 0f ? dust / Mathf.Max(DustKgPerDepth, 1e-9f) : 0f;
			float dx = spare > 0f ? spare / Mathf.Max(SpareKgPerDepth, 1e-9f) : 0f;
			float depth = ds + da + dd + dx;
			if (!(depth > 0f))
			{
				return new Color32(0, 0, 0, 0);
			}
			float alpha = Mathf.Clamp01(MaxOpacity) * (1f - Mathf.Exp(-depth));
			if (alpha < MinOpacity)
			{
				return new Color32(0, 0, 0, 0);
			}
			Color c = (SootColor * ds + AshColor * da + DustColor * dd + SpareColor * dx) / depth;
			c.a = alpha;
			return c;
		}
	}

	/// <summary>The drawing half of <see cref="SmokeHaze"/>. Not for direct use.</summary>
	public sealed class SmokeHazeRenderer : MonoBehaviour
	{
		// The captured region snaps to this many cells, so it changes rarely while the camera pans
		// and the two textures usually cover the same cells, which is what lets them blend.
		private const int Snap = 16;
		private const int MarginCells = 6;

		private Material material;
		private Mesh mesh;
		private Texture2D current;
		private Texture2D previous;
		private Color32[] pixels = new Color32[0];
		private int originX, originY, width, height;
		private float lastCaptureTime = -1f;
		private float captureInterval = 0.2f;

		internal void Init(Shader haze)
		{
			material = new Material(haze) { renderQueue = 3500 };
			mesh = new Mesh { name = "OniFramework.SmokeHaze" };
			mesh.MarkDynamic();
		}

		private void OnDestroy()
		{
			SmokeHaze.Forget(this);
			if (mesh != null) Destroy(mesh);
			if (material != null) Destroy(material);
			if (current != null) Destroy(current);
			if (previous != null) Destroy(previous);
		}

		internal unsafe void Capture(SimExtFrame.PublishedProperty field)
		{
			int gw = Grid.WidthInCells, gh = Grid.HeightInCells;
			if (gw <= 0 || gh <= 0)
			{
				return;
			}
			int x0 = 0, y0 = 0, x1 = gw, y1 = gh;
			Camera cam = Camera.main;
			if (cam != null && cam.orthographic)
			{
				float hh = cam.orthographicSize, hw = hh * cam.aspect;
				Vector3 p = cam.transform.position;
				x0 = Mathf.FloorToInt((p.x - hw) / Snap) * Snap - MarginCells;
				y0 = Mathf.FloorToInt((p.y - hh) / Snap) * Snap - MarginCells;
				x1 = Mathf.CeilToInt((p.x + hw) / Snap) * Snap + MarginCells;
				y1 = Mathf.CeilToInt((p.y + hh) / Snap) * Snap + MarginCells;
			}
			x0 = Mathf.Clamp(x0, 0, gw);
			y0 = Mathf.Clamp(y0, 0, gh);
			x1 = Mathf.Clamp(x1, 0, gw);
			y1 = Mathf.Clamp(y1, 0, gh);
			int w = x1 - x0, h = y1 - y0;
			if (w <= 0 || h <= 0)
			{
				return;
			}

			bool moved = w != width || h != height || x0 != originX || y0 != originY;
			if (current == null || current.width != w || current.height != h)
			{
				if (current != null) Destroy(current);
				if (previous != null) Destroy(previous);
				current = NewTexture(w, h);
				previous = NewTexture(w, h);
				pixels = new Color32[w * h];
			}
			else
			{
				Texture2D swap = previous;
				previous = current;
				current = swap;
			}
			originX = x0;
			originY = y0;
			width = w;
			height = h;

			float* data = (float*)field.Data;
			int lanes = field.Arity;
			int padW = gw + 2;
			int smoky = 0;
			for (int y = 0; y < h; y++)
			{
				int row = (y0 + y + 1) * padW;
				for (int x = 0; x < w; x++)
				{
					long o = (long)(row + x0 + x + 1) * lanes;
					Color32 t = SmokeHaze.Texel(data[o], data[o + 1], data[o + 2], data[o + 3]);
					pixels[y * w + x] = t;
					if (t.a > 0)
					{
						smoky++;
					}
				}
			}
			SmokeHaze.SmokyCells = smoky;
			current.SetPixels32(pixels);
			current.Apply(false);
			if (moved)
			{
				// A new region has no previous of its own: start the blend from this one.
				previous.SetPixels32(pixels);
				previous.Apply(false);
				RebuildQuad();
			}

			float now = Time.time;
			if (lastCaptureTime >= 0f)
			{
				float gap = Mathf.Clamp(now - lastCaptureTime, 0.02f, 2f);
				captureInterval += (gap - captureInterval) * 0.3f;
			}
			lastCaptureTime = now;
		}

		// Cell (x, y) spans [x, x + 1] x [y, y + 1] in world units, so texel centres land on cell
		// centres. Just behind the flames, which draw at FXFront. Rebuilt only when the captured
		// region moves.
		private void RebuildQuad()
		{
			float z = Grid.GetLayerZ(Grid.SceneLayer.FXFront) + 0.02f;
			mesh.Clear();
			mesh.vertices = new[]
			{
				new Vector3(originX, originY, z),
				new Vector3(originX + width, originY, z),
				new Vector3(originX + width, originY + height, z),
				new Vector3(originX, originY + height, z),
			};
			mesh.uv = new[] { new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(1f, 1f),
				new Vector2(0f, 1f) };
			mesh.triangles = new[] { 0, 2, 1, 0, 3, 2 };
			mesh.RecalculateBounds();
		}

		private static Texture2D NewTexture(int w, int h)
		{
			return new Texture2D(w, h, TextureFormat.RGBA32, false)
			{
				filterMode = FilterMode.Bilinear,
				wrapMode = TextureWrapMode.Clamp,
				name = "OniFramework.SmokeHaze.Field",
			};
		}

		private void LateUpdate()
		{
			if (current == null || SmokeHaze.SmokyCells == 0 || material == null)
			{
				return;
			}
			float blend = lastCaptureTime < 0f ? 1f
				: Mathf.Clamp01((Time.time - lastCaptureTime) / Mathf.Max(captureInterval, 0.02f));
			material.SetTexture("_MainTex", current);
			material.SetTexture("_PrevTex", previous);
			material.SetFloat("_Blend", blend);

			Graphics.DrawMesh(mesh, Matrix4x4.identity, material, 0, null, 0, null, false, false);
		}
	}
}
