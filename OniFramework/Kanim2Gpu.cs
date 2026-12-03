using System;
using System.Collections.Generic;
using OniFramework.Kanim2;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// GPU implementation of <see cref="IKanim2PixelOps"/> on the decoded source
	/// textures, by the kernels of Kanim2Measure.compute (bundle oniframework-compute). Each pass is one buffer upload,
	/// one Dispatch per source texture (per source pair for Same) and one GetData; no pixel is read back. The numbers are
	/// Kanim2Pack.CpuPixelOps' (PixelHash included), so the plan is the CPU plan.
	/// </summary>
	internal sealed class Kanim2Gpu : IKanim2PixelOps
	{
		private const string ShaderName = "Kanim2Measure";
		private const int Tile = 8;
		private const int MaxGroups = 65535;

		private static readonly int SrcId = Shader.PropertyToID("_Src");
		private static readonly int SrcBId = Shader.PropertyToID("_SrcB");
		private static readonly int RectsId = Shader.PropertyToID("_Rects");
		private static readonly int IdsId = Shader.PropertyToID("_Ids");
		private static readonly int OutId = Shader.PropertyToID("_Out");
		private static readonly int IdBaseId = Shader.PropertyToID("_IdBase");
		private static readonly int SrcHId = Shader.PropertyToID("_SrcH");
		private static readonly int SrcHBId = Shader.PropertyToID("_SrcHB");

		private readonly ComputeShader cs;
		private readonly int kBounds, kHash, kSame;
		private readonly Func<Kanim2Image, Placed> textureOf;

		/// <summary>Where a source's pixels sit on the GPU: the texture and the top-left of the
		/// source in it, top-down (an atlas holds many sources; a source with its own texture sits at 0, 0).</summary>
		internal struct Placed
		{
			public readonly Texture2D Tex;
			public readonly int X, Y;

			public Placed(Texture2D tex, int x, int y)
			{
				Tex = tex;
				X = x;
				Y = y;
			}
		}

		/// <summary>Dispatches and GetData calls since the process started (facts for the bench).</summary>
		internal static long Dispatches, Readbacks;

		/// <summary>Stopwatch ticks spent in the passes since the process started (the loader's measure= field).</summary>
		internal static long Ticks;

		/// <summary>Diagnostics: ticks per part of a pass, the shortest and longest GetData, and
		/// the thread groups dispatched, since the process started.</summary>
		internal static long PrepTicks, AllocTicks, DispTicks, GetTicks, RelTicks, GetMinTicks = long.MaxValue, GetMaxTicks, Groups;

		private static long Now() => System.Diagnostics.Stopwatch.GetTimestamp();

		/// <summary>One "split ..." field group for KANIM2-BOOT (ms).</summary>
		internal static string Split()
		{
			return "split prep=" + Ms(PrepTicks) + " alloc=" + Ms(AllocTicks) + " disp=" + Ms(DispTicks) + " get=" + Ms(GetTicks) +
				" rel=" + Ms(RelTicks) + " getMin=" + Ms(GetMinTicks == long.MaxValue ? 0 : GetMinTicks) + " getMax=" + Ms(GetMaxTicks) +
				" groups=" + Groups;
		}

		private static string Ms(long t) =>
			(t * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

		private Kanim2Gpu(ComputeShader cs, Func<Kanim2Image, Placed> textureOf)
		{
			this.cs = cs;
			this.textureOf = textureOf;
			kBounds = cs.FindKernel("Kanim2Bounds");
			kHash = cs.FindKernel("Kanim2Hash");
			kSame = cs.FindKernel("Kanim2Same");
		}

		/// <summary>The ops, or null with the reason: no compute support, the shader or a kernel missing or unsupported.
		/// <paramref name="textureOf"/> gives where a source's decoded pixels sit.</summary>
		internal static Kanim2Gpu TryCreate(Func<Kanim2Image, Placed> textureOf, out string why)
		{
			why = null;
			if (!SystemInfo.supportsComputeShaders)
			{
				why = "supportsComputeShaders false on " + SystemInfo.graphicsDeviceType;
				return null;
			}
			string loadLine = null;
			ComputeShader shader = ShaderBundles.LoadComputeFramework(ShaderName, m => loadLine = m);
			if (shader == null)
			{
				why = "no compute shader " + ShaderName + (loadLine == null ? "" : " (" + loadLine + ")");
				return null;
			}
			foreach (string k in new[] { "Kanim2Bounds", "Kanim2Hash", "Kanim2Same" })
			{
				if (!shader.HasKernel(k))
				{
					why = "kernel " + k + " missing";
					return null;
				}
				if (!shader.IsSupported(shader.FindKernel(k)))
				{
					why = "kernel " + k + " not supported on " + SystemInfo.graphicsDeviceType;
					return null;
				}
			}
			return new Kanim2Gpu(shader, textureOf);
		}

		public int[] Bounds(IList<Kanim2Region> regions)
		{
			int n = regions.Count;
			var init = new uint[n * 4];
			for (int i = 0; i < n; i++)
			{
				init[i * 4] = uint.MaxValue;
				init[i * 4 + 1] = uint.MaxValue;
			}
			uint[] got = Run(kBounds, regions, null, init);
			var o = new int[n * 4];
			for (int i = 0; i < n; i++)
			{
				if (got[i * 4 + 2] == 0)
				{
					o[i * 4] = o[i * 4 + 1] = o[i * 4 + 2] = o[i * 4 + 3] = -1;
					continue;
				}
				o[i * 4] = (int)got[i * 4];
				o[i * 4 + 1] = (int)got[i * 4 + 1];
				o[i * 4 + 2] = (int)got[i * 4 + 2] - 1;
				o[i * 4 + 3] = (int)got[i * 4 + 3] - 1;
			}
			return o;
		}

		public ulong[] Hashes(IList<Kanim2Region> regions)
		{
			int n = regions.Count;
			uint[] got = Run(kHash, regions, null, new uint[n * 2]);
			var o = new ulong[n];
			for (int i = 0; i < n; i++)
			{
				o[i] = (ulong)got[i * 2 + 1] << 32 | got[i * 2];
			}
			return o;
		}

		public bool[] Same(IList<Kanim2Region> a, IList<Kanim2Region> b)
		{
			int n = a.Count;
			var o = new bool[n];
			var live = new List<int>(n);
			for (int i = 0; i < n; i++)
			{
				if (a[i].W == b[i].W && a[i].H == b[i].H)
				{
					live.Add(i);
				}
			}
			if (live.Count == 0)
			{
				return o;
			}
			var la = new List<Kanim2Region>(live.Count);
			var lb = new List<Kanim2Region>(live.Count);
			foreach (int i in live)
			{
				la.Add(a[i]);
				lb.Add(b[i]);
			}
			uint[] got = Run(kSame, la, lb, new uint[live.Count]);
			for (int j = 0; j < live.Count; j++)
			{
				o[live[j]] = got[j] == 0;
			}
			return o;
		}

		/// <summary>One pass: rects (one per region, or two per pair when <paramref name="b"/> is given) and the slot ids
		/// grouped by GPU texture (pair of textures; an atlas holds many sources, 5.10) go up once; one Dispatch per group
		/// (split at 65535 regions);
		/// <paramref name="init"/> is the output's start value and the output comes back in one GetData.</summary>
		private uint[] Run(int kernel, IList<Kanim2Region> a, IList<Kanim2Region> b, uint[] init)
		{
			long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
			try
			{
				return RunTimed(kernel, a, b, init);
			}
			finally
			{
				Ticks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
			}
		}

		private uint[] RunTimed(int kernel, IList<Kanim2Region> a, IList<Kanim2Region> b, uint[] init)
		{
			long t0Prep = Now();
			int n = a.Count;
			int per = b == null ? 1 : 2;
			var rects = new int[n * per * 4];
			var groups = new Dictionary<KeyValuePair<Texture2D, Texture2D>, List<int>>(new PairComparer());
			var order = new List<KeyValuePair<Texture2D, Texture2D>>();
			for (int i = 0; i < n; i++)
			{
				Placed pa = PlacedOf(a[i].Source);
				Put(rects, i * per, a[i], pa);
				Texture2D tb = null;
				if (b != null)
				{
					Placed pb = PlacedOf(b[i].Source);
					Put(rects, i * per + 1, b[i], pb);
					tb = pb.Tex;
				}
				var key = new KeyValuePair<Texture2D, Texture2D>(pa.Tex, tb);
				if (!groups.TryGetValue(key, out List<int> ids))
				{
					groups[key] = ids = new List<int>();
					order.Add(key);
				}
				ids.Add(i);
			}
			var idList = new uint[n];
			int at = 0;
			var spans = new List<int[]>(order.Count);
			foreach (KeyValuePair<Texture2D, Texture2D> key in order)
			{
				List<int> ids = groups[key];
				spans.Add(new[] { at, ids.Count });
				foreach (int i in ids)
				{
					idList[at++] = (uint)i;
				}
			}
			long tA = Now();
			PrepTicks += tA - t0Prep;
			var rectBuf = new ComputeBuffer(n * per, 16);
			var idBuf = new ComputeBuffer(n, 4);
			var outBuf = new ComputeBuffer(init.Length, 4);
			try
			{
				rectBuf.SetData(rects);
				idBuf.SetData(idList);
				outBuf.SetData(init);
				cs.SetBuffer(kernel, RectsId, rectBuf);
				cs.SetBuffer(kernel, IdsId, idBuf);
				cs.SetBuffer(kernel, OutId, outBuf);
				long tD = Now();
				AllocTicks += tD - tA;
				for (int g = 0; g < order.Count; g++)
				{
					KeyValuePair<Texture2D, Texture2D> key = order[g];
					Texture2D ta = key.Key;
					cs.SetTexture(kernel, SrcId, ta);
					cs.SetInt(SrcHId, ta.height);
					// Every kernel declares _SrcB only if it reads it; Bounds and Hash do not.
					if (b != null)
					{
						Texture2D tb = key.Value;
						cs.SetTexture(kernel, SrcBId, tb);
						cs.SetInt(SrcHBId, tb.height);
					}
					int start = spans[g][0], count = spans[g][1];
					int maxW = 1, maxH = 1;
					for (int j = start; j < start + count; j++)
					{
						Kanim2Region r = a[(int)idList[j]];
						maxW = Math.Max(maxW, r.W);
						maxH = Math.Max(maxH, r.H);
					}
					for (int s = 0; s < count; s += MaxGroups)
					{
						cs.SetInt(IdBaseId, start + s);
						cs.Dispatch(kernel, (maxW + Tile - 1) / Tile, (maxH + Tile - 1) / Tile, Math.Min(MaxGroups, count - s));
						Dispatches++;
						Groups += (long)((maxW + Tile - 1) / Tile) * ((maxH + Tile - 1) / Tile) * Math.Min(MaxGroups, count - s);
					}
				}
				var got = new uint[init.Length];
				long tG = Now();
				DispTicks += tG - tD;
				outBuf.GetData(got);
				long gt = Now() - tG;
				GetTicks += gt;
				GetMinTicks = Math.Min(GetMinTicks, gt);
				GetMaxTicks = Math.Max(GetMaxTicks, gt);
				Readbacks++;
				return got;
			}
			finally
			{
				long tR = Now();
				rectBuf.Release();
				idBuf.Release();
				outBuf.Release();
				RelTicks += Now() - tR;
			}
		}

		private Placed PlacedOf(Kanim2Image img)
		{
			Placed p = textureOf(img);
			if (p.Tex == null)
			{
				throw new InvalidOperationException("kanim2 GPU measure: a source image has no decoded texture");
			}
			return p;
		}

		// The region's rect in its GPU texture: offset by where the source sits (5.10), rows top-down.
		private static void Put(int[] rects, int slot, Kanim2Region r, Placed p)
		{
			rects[slot * 4] = p.X + r.X;
			rects[slot * 4 + 1] = p.Y + r.Y;
			rects[slot * 4 + 2] = r.W;
			rects[slot * 4 + 3] = r.H;
		}

		private sealed class PairComparer : IEqualityComparer<KeyValuePair<Texture2D, Texture2D>>
		{
			public bool Equals(KeyValuePair<Texture2D, Texture2D> x, KeyValuePair<Texture2D, Texture2D> y) =>
				ReferenceEquals(x.Key, y.Key) && ReferenceEquals(x.Value, y.Value);

			public int GetHashCode(KeyValuePair<Texture2D, Texture2D> p) =>
				System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(p.Key) * 31 +
				(p.Value == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(p.Value));
		}
	}
}
