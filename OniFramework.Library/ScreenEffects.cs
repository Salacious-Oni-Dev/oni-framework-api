using System;
using System.Collections.Generic;
using UnityEngine;

namespace OniFramework
{
	/// <summary>Which cameras a pass draws on. v1 has one: the world view (Klei's Overlay camera).</summary>
	[Flags]
	public enum ScreenEffectCameras
	{
		None = 0,
		/// <summary>Klei's Overlay camera: the lit world plus overlay-layer objects, never the HUD.</summary>
		World = 1,
	}

	/// <summary>The clock a pass's <c>_FxTime</c> and <see cref="ScreenEffectFrame.Time"/> follow.</summary>
	public enum ScreenEffectClock
	{
		/// <summary><c>Time.unscaledTime</c>: keeps moving while paused. The default.</summary>
		Unscaled,
		/// <summary><c>GameClock.GetTime()</c>: stops when paused, follows game speed.</summary>
		Game,
	}

	/// <summary>
	/// One point a point-centred pass is drawn around, in WORLD terms. The framework turns it into
	/// screen terms every rendered frame, so a consumer never touches the camera.
	/// </summary>
	public struct ScreenEffectPoint
	{
		/// <summary>World units (<c>Grid.CellToPosCCC</c> gives a cell's centre).</summary>
		public Vector2 WorldCentre;
		/// <summary>Radius of influence, in cells. A pass should change nothing beyond it.</summary>
		public float RadiusCells;
		/// <summary>0 = invisible, 1 = nominal; clamped to [0, 2].</summary>
		public float Strength;
		/// <summary>Consumer-driven animation phase, seconds-like. May run backwards. Wrapped at <see cref="ScreenEffects.PhaseWrapSeconds"/>.</summary>
		public float Phase;
		/// <summary>Chromatic split, [0, 1].</summary>
		public float ColourShift;
		/// <summary>Time-dilation shimmer, [0, 1].</summary>
		public float Shimmer;
		/// <summary>Ripple rings across the radius; &lt;= 0 means the default, 3.</summary>
		public float Rings;
		/// <summary>rgb = rim tint, a = tint amount [0, 1].</summary>
		public Color Tint;
	}

	/// <summary>What a consumer passes to <see cref="ScreenEffects.Register"/>.</summary>
	public sealed class ScreenEffectSpec
	{
		/// <summary>Unique; <c>"&lt;ModTag&gt;.&lt;Name&gt;"</c>, e.g. <c>"FxSandbox.SpacetimeWarp"</c>.</summary>
		public string Id;
		/// <summary>Owned by the consumer; the framework never destroys it.</summary>
		public Material Material;
		/// <summary>Ascending; ties broken by registration order.</summary>
		public int Order;
		public ScreenEffectCameras Cameras = ScreenEffectCameras.World;
		public ScreenEffectClock Clock = ScreenEffectClock.Unscaled;
		/// <summary>False (the default): the pass costs NOTHING while it has no points.</summary>
		public bool DrawWithoutPoints;
		/// <summary>Shader keyword enabled while <see cref="ScreenEffects.CheapMode"/> is on. Null: none.</summary>
		public string CheapKeyword;
		/// <summary>Called once per rendered frame while drawn, inside the render callback.</summary>
		public Action<ScreenEffectFrame> Update;
	}

	/// <summary>Handed to <see cref="ScreenEffectSpec.Update"/>, inside the render callback.</summary>
	public struct ScreenEffectFrame
	{
		public ScreenEffectHandle Handle;
		/// <summary>The Overlay camera. It has already moved for this frame.</summary>
		public Camera Camera;
		public Material Material;
		/// <summary>Per <see cref="ScreenEffectSpec.Clock"/>, wrapped at <see cref="ScreenEffects.PhaseWrapSeconds"/>.</summary>
		public float Time;
		/// <summary>The delta matching <see cref="Time"/>'s clock for this frame.</summary>
		public float DeltaTime;
		/// <summary><c>UnityEngine.Time.frameCount</c>.</summary>
		public int RenderFrame;

		/// <summary>A world position in viewport terms: 0..1, (0,0) bottom-left.</summary>
		public Vector2 WorldToViewport(Vector2 world)
		{
			if (Camera == null)
			{
				return new Vector2(0.5f, 0.5f);
			}
			Vector3 v = Camera.WorldToViewportPoint(new Vector3(world.x, world.y, 0f));
			return new Vector2(v.x, v.y);
		}

		/// <summary>A length in cells as a fraction of the viewport's height: cells / (2 * orthographicSize).</summary>
		public float CellsToViewportHeight(float cells)
		{
			if (Camera == null || Camera.orthographicSize <= 0f)
			{
				return 0f;
			}
			return cells * Grid.CellSizeInMeters / (2f * Camera.orthographicSize);
		}
	}

	/// <summary>
	/// A registered pass. Dispose to remove it. Every member is safe to call at any time, including
	/// from inside an <see cref="ScreenEffectSpec.Update"/> callback: changes that touch Klei's list
	/// are deferred to the framework's next <c>LateUpdate</c>.
	/// </summary>
	public sealed class ScreenEffectHandle : IDisposable
	{
		internal readonly ScreenEffectSpec Spec;
		internal readonly int Sequence;
		internal readonly ScreenEffectPoint[] Points = new ScreenEffectPoint[ScreenEffects.MaxPoints];
		internal bool Disposed;
		// Cached once: Klei's List.Remove matches by delegate equality, so a fresh lambda per call
		// would never be removed.
		internal readonly Func<RenderTexture, Material> Draw;
		private bool enabled = true;

		internal ScreenEffectHandle(ScreenEffectSpec spec, int sequence)
		{
			Spec = spec;
			Sequence = sequence;
			Draw = source => ScreenEffects.Draw(this, source);
		}

		public string Id => Spec.Id;

		/// <summary>Default true. A disabled pass is taken out of Klei's list on the next LateUpdate.</summary>
		public bool Enabled
		{
			get => enabled;
			set
			{
				if (enabled == value)
				{
					return;
				}
				enabled = value;
				ScreenEffects.MarkDirty();
			}
		}

		/// <summary>True while bound to a camera and actually drawing.</summary>
		public bool IsLive { get; internal set; }

		public int PointCount { get; private set; }

		/// <summary>Copies at most <see cref="ScreenEffects.MaxPoints"/> points; the rest are ignored.</summary>
		public void SetPoints(IList<ScreenEffectPoint> points)
		{
			int n = points == null ? 0 : Math.Min(points.Count, ScreenEffects.MaxPoints);
			for (int i = 0; i < n; i++)
			{
				Points[i] = points[i];
			}
			SetCount(n);
		}

		/// <summary>Exactly one point.</summary>
		public void SetPoint(ScreenEffectPoint point)
		{
			Points[0] = point;
			SetCount(1);
		}

		public void ClearPoints()
		{
			SetCount(0);
		}

		public void Dispose()
		{
			if (Disposed)
			{
				return;
			}
			Disposed = true;
			ScreenEffects.Remove(this);
		}

		// Klei's list only changes when a pass starts or stops needing to draw, so a count that stays
		// on the same side of zero costs no rebind.
		private void SetCount(int n)
		{
			bool crossed = (PointCount > 0) != (n > 0);
			PointCount = n;
			if (crossed && !Spec.DrawWithoutPoints)
			{
				ScreenEffects.MarkDirty();
			}
		}
	}

	/// <summary>
	/// A FULL-SCREEN PASS OVER THE WORLD VIEW, FOR ANY MOD. Register a material; the framework puts it
	/// on Klei's own hook (<c>CameraController.RegisterCustomScreenPostProcessingEffect</c>, the one
	/// the DLC4 large comet uses), feeds it up to <see cref="MaxPoints"/> world-anchored points in
	/// screen terms every rendered frame, and keeps it bound across game loads. The HUD is never
	/// drawn over: the hook sits on the Overlay camera, and the UI cameras render after it.
	///
	/// PURE VISUAL. A pass writes nothing to the sim, sends no sim message, touches no RNG and saves
	/// nothing. A consumer's <see cref="ScreenEffectSpec.Update"/> may READ sim state; writing from it
	/// is against the contract (documented, checked in review, not enforceable in C#). Handles live
	/// for the process; a consumer re-creates its points from its own saved state on load.
	///
	/// TWO HAZARDS IN KLEI'S HOOK, ABSORBED HERE (oni/docs/spacetime-warp-effect.md §1.4, §3.6):
	/// H1 Klei iterates its list with foreach while calling each pass, so a register or unregister
	/// from inside a pass throws. Klei's list is therefore touched ONLY from the driver's LateUpdate
	/// (<see cref="Rebind"/>), never from <see cref="Draw"/>. H2 the list lives on one
	/// CameraController's Overlay camera and dies with it on every load; the driver notices
	/// <c>CameraController.Instance</c> changing and binds again.
	///
	/// ZERO COST WHEN IDLE. A pass with no points (and <see cref="ScreenEffectSpec.DrawWithoutPoints"/>
	/// false), a disabled pass or an unsupported shader is not in Klei's list at all, so with nothing
	/// live the hook takes its vanilla one-copy branch. Each live pass costs Klei's chain two extra
	/// full-screen blits plus its own.
	///
	/// No Harmony: the hook is public.
	/// </summary>
	public static class ScreenEffects
	{
		public const int MaxPoints = 8;

		/// <summary>
		/// <c>_FxTime</c> and every point's Phase wrap here. 1024 keeps <c>sin()</c> arguments small in
		/// single precision, and with an integer ripple speed the ripple stays continuous across the
		/// wrap.
		/// </summary>
		public static float PhaseWrapSeconds = 1024f;

		private static readonly List<ScreenEffectHandle> handles = new List<ScreenEffectHandle>();
		private static readonly List<ScreenEffectHandle> bound = new List<ScreenEffectHandle>();
		private static readonly List<ScreenEffectHandle> want = new List<ScreenEffectHandle>();
		private static readonly Vector4[] a = new Vector4[MaxPoints];
		private static readonly Vector4[] b = new Vector4[MaxPoints];
		private static readonly Vector4[] c = new Vector4[MaxPoints];
		private static readonly int PointAId = Shader.PropertyToID("_FxPointA");
		private static readonly int PointBId = Shader.PropertyToID("_FxPointB");
		private static readonly int PointCId = Shader.PropertyToID("_FxPointC");
		private static readonly int PointCountId = Shader.PropertyToID("_FxPointCount");
		private static readonly int AspectId = Shader.PropertyToID("_FxAspect");
		private static readonly int TimeId = Shader.PropertyToID("_FxTime");
		private static readonly Comparison<ScreenEffectHandle> ByOrder = (x, y) =>
			x.Spec.Order != y.Spec.Order ? x.Spec.Order.CompareTo(y.Spec.Order) : x.Sequence.CompareTo(y.Sequence);
		private static CameraController boundTo;
		private static bool dirty;
		private static int sequence;
		private static ScreenEffectsDriver driver;
		private static bool cheapModeSet;
		private static bool cheapMode;

		/// <summary>Bumps on every register and dispose.</summary>
		public static int Revision { get; private set; }

		/// <summary>Total pass draws served since process start. Advances once per live pass per rendered frame.</summary>
		public static long PassesDrawn { get; private set; }

		/// <summary>Passes currently in Klei's list.</summary>
		public static int LivePasses { get; private set; }

		/// <summary>An Update callback threw. The pass was disabled; the id and exception are passed on.</summary>
		public static event Action<string, Exception> UpdateFailed;

		/// <summary>The ids of every registered pass, in registration order.</summary>
		public static IEnumerable<string> Registered
		{
			get
			{
				var ids = new List<string>(handles.Count);
				for (int i = 0; i < handles.Count; i++)
				{
					ids.Add(handles[i].Spec.Id);
				}
				return ids;
			}
		}

		/// <summary>
		/// Low-end fallback for every pass that declared a <see cref="ScreenEffectSpec.CheapKeyword"/>.
		/// Defaults to <c>SystemInfo.graphicsShaderLevel &lt; 45</c> (UNVERIFIED as the threshold that
		/// matters on real low-end hardware).
		/// </summary>
		public static bool CheapMode
		{
			get
			{
				if (!cheapModeSet)
				{
					cheapMode = SystemInfo.graphicsShaderLevel < 45;
					cheapModeSet = true;
				}
				return cheapMode;
			}
			set
			{
				cheapMode = value;
				cheapModeSet = true;
				for (int i = 0; i < handles.Count; i++)
				{
					ApplyCheapKeyword(handles[i].Spec);
				}
			}
		}

		/// <summary>
		/// Registers a pass. Returns null (and logs one warning) on a null spec, a null or empty Id,
		/// a null Material or a duplicate Id. The pass is bound on the next LateUpdate, so a pass
		/// registered in a frame's Update draws in that same frame.
		/// </summary>
		public static ScreenEffectHandle Register(ScreenEffectSpec spec)
		{
			if (spec == null || string.IsNullOrEmpty(spec.Id))
			{
				FrameworkLog.Warn("ScreenEffects: Register refused a spec with no Id.");
				return null;
			}
			if (spec.Material == null)
			{
				FrameworkLog.Warn("ScreenEffects: Register refused '" + spec.Id + "': no Material.");
				return null;
			}
			if (TryGet(spec.Id, out _))
			{
				FrameworkLog.Warn("ScreenEffects: Register refused '" + spec.Id + "': that Id is already registered.");
				return null;
			}
			var h = new ScreenEffectHandle(spec, sequence++);
			ApplyCheapKeyword(spec);
			handles.Add(h);
			Revision++;
			dirty = true;
			EnsureDriver();
			return h;
		}

		public static bool TryGet(string id, out ScreenEffectHandle handle)
		{
			for (int i = 0; i < handles.Count; i++)
			{
				if (handles[i].Spec.Id == id)
				{
					handle = handles[i];
					return true;
				}
			}
			handle = null;
			return false;
		}

		internal static void MarkDirty()
		{
			dirty = true;
		}

		// The handle stays in `bound` (and so in Klei's list) until the next Rebind takes it out;
		// until then Draw serves it as an identity pass.
		internal static void Remove(ScreenEffectHandle h)
		{
			if (handles.Remove(h))
			{
				Revision++;
			}
			dirty = true;
		}

		private static void ApplyCheapKeyword(ScreenEffectSpec spec)
		{
			if (string.IsNullOrEmpty(spec.CheapKeyword) || spec.Material == null)
			{
				return;
			}
			if (CheapMode)
			{
				spec.Material.EnableKeyword(spec.CheapKeyword);
			}
			else
			{
				spec.Material.DisableKeyword(spec.CheapKeyword);
			}
		}

		private static void EnsureDriver()
		{
			if (driver != null)
			{
				return;
			}
			var go = new GameObject("OniFramework.ScreenEffects");
			UnityEngine.Object.DontDestroyOnLoad(go);
			driver = go.AddComponent<ScreenEffectsDriver>();
		}

		internal static void ForgetDriver(ScreenEffectsDriver d)
		{
			if (ReferenceEquals(driver, d))
			{
				driver = null;
			}
		}

		/// <summary>
		/// Called from the driver's LateUpdate. The ONLY place Klei's list is touched (H1): never from
		/// inside <see cref="Draw"/>, because Klei iterates that list with foreach while calling Draw.
		/// </summary>
		internal static void Rebind()
		{
			CameraController cc = CameraController.Instance;
			if (cc == null)
			{
				cc = null;  // a destroyed controller (Unity null) becomes a real null
			}
			bool boundDestroyed = !ReferenceEquals(boundTo, null) && boundTo == null;
			if (boundDestroyed || !ReferenceEquals(cc, boundTo))
			{
				// H2: a new game, or the menu. The old controller's list died with its camera, so there
				// is nothing to unregister from.
				bound.Clear();
				boundTo = cc;
				for (int i = 0; i < handles.Count; i++)
				{
					handles[i].IsLive = false;
				}
				LivePasses = 0;
				dirty = true;
			}
			if (!dirty || boundTo == null)
			{
				return;
			}
			dirty = false;
			for (int i = 0; i < bound.Count; i++)
			{
				bound[i].IsLive = false;
				boundTo.UnregisterCustomScreenPostProcessingEffect(bound[i].Draw);
			}
			bound.Clear();
			want.Clear();
			for (int i = 0; i < handles.Count; i++)
			{
				ScreenEffectHandle h = handles[i];
				h.IsLive = false;
				Material m = h.Spec.Material;
				bool draws = h.Enabled
					&& (h.Spec.Cameras & ScreenEffectCameras.World) != 0
					&& m != null && m.shader != null && m.shader.isSupported
					&& (h.Spec.DrawWithoutPoints || h.PointCount > 0);
				if (draws)
				{
					want.Add(h);
				}
			}
			want.Sort(ByOrder);
			for (int i = 0; i < want.Count; i++)
			{
				boundTo.RegisterCustomScreenPostProcessingEffect(want[i].Draw);
				bound.Add(want[i]);
				want[i].IsLive = true;
			}
			want.Clear();
			LivePasses = bound.Count;
		}

		/// <summary>Klei calls this inside <c>CustomActiveScreenPostProcessingEffects.OnRenderImage</c>.</summary>
		internal static Material Draw(ScreenEffectHandle h, RenderTexture source)
		{
			Material m = h.Spec.Material;
			Camera cam = boundTo == null ? null : boundTo.overlayCamera;
			bool game = h.Spec.Clock == ScreenEffectClock.Game && GameClock.Instance != null;
			float time = Wrap(game ? GameClock.Instance.GetTime() : Time.unscaledTime);
			float dt = game ? Time.deltaTime : Time.unscaledDeltaTime;
			// Disposed or disabled since the last LateUpdate, but still in Klei's list until the next
			// Rebind: an identity pass (count 0) until then.
			if (h.Disposed || !h.Enabled || cam == null)
			{
				WritePoints(h, m, null, 0, source, time);
				return m;
			}
			if (h.Spec.Update != null)
			{
				try
				{
					h.Spec.Update(new ScreenEffectFrame
					{
						Handle = h,
						Camera = cam,
						Material = m,
						Time = time,
						DeltaTime = dt,
						RenderFrame = Time.frameCount,
					});
				}
				catch (Exception e)
				{
					h.Enabled = false;  // deferred: marks dirty, unbinds on the next LateUpdate
					FrameworkLog.Warn("ScreenEffects: " + h.Spec.Id + " Update threw, pass disabled: " + e.Message);
					UpdateFailed?.Invoke(h.Spec.Id, e);
					WritePoints(h, m, null, 0, source, time);
					return m;
				}
			}
			WritePoints(h, m, cam, h.PointCount, source, time);
			PassesDrawn++;
			return m;
		}

		// A consumer may set PhaseWrapSeconds; zero or less would make Repeat return NaN.
		private static float Wrap(float t)
		{
			return Mathf.Repeat(t, PhaseWrapSeconds > 1f ? PhaseWrapSeconds : 1024f);
		}

		// All seven uniforms every time, the arrays always at full length: Unity fixes a material
		// array's size at its first SetVectorArray, so a shorter first write would truncate it for good.
		private static void WritePoints(ScreenEffectHandle h, Material m, Camera cam, int n, RenderTexture source, float time)
		{
			float halfHeight = cam == null || cam.orthographicSize <= 0f ? 1f : cam.orthographicSize;
			for (int i = 0; i < MaxPoints; i++)
			{
				if (i < n)
				{
					ScreenEffectPoint p = h.Points[i];
					Vector3 v = cam.WorldToViewportPoint(new Vector3(p.WorldCentre.x, p.WorldCentre.y, 0f));
					float r = p.RadiusCells * Grid.CellSizeInMeters / (2f * halfHeight);
					a[i] = new Vector4(v.x, v.y, r, Mathf.Clamp(p.Strength, 0f, 2f));
					b[i] = new Vector4(Wrap(p.Phase), Mathf.Clamp01(p.ColourShift),
						Mathf.Clamp01(p.Shimmer), p.Rings > 0f ? p.Rings : 3f);
					c[i] = new Vector4(p.Tint.r, p.Tint.g, p.Tint.b, Mathf.Clamp01(p.Tint.a));
				}
				else
				{
					a[i] = Vector4.zero;
					b[i] = Vector4.zero;
					c[i] = Vector4.zero;
				}
			}
			m.SetVectorArray(PointAId, a);
			m.SetVectorArray(PointBId, b);
			m.SetVectorArray(PointCId, c);
			m.SetFloat(PointCountId, n);
			m.SetFloat(AspectId, source != null && source.height > 0 ? (float)source.width / source.height : 1f);
			m.SetFloat(TimeId, time);
		}
	}

	/// <summary>The LateUpdate half of <see cref="ScreenEffects"/>. Not for direct use.</summary>
	public sealed class ScreenEffectsDriver : MonoBehaviour
	{
		private void LateUpdate()
		{
			ScreenEffects.Rebind();
		}

		private void OnDestroy()
		{
			ScreenEffects.ForgetDriver(this);
		}
	}
}
