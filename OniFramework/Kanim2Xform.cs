using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Unity.Collections;
using UnityEngine;

namespace OniFramework.Kanim2
{
	/// <summary>
	/// The per-part transform of the
	/// kanim2 bind properties offset, rotation and stretch, drawn by the kanim2 shader variant
	/// (OniFramework/Kanim2BatchedAnimation, the HLSL port of Klei/BatchedAnimation in the framework shader bundle).
	/// <list type="bullet">
	/// <item>Offset goes in the two fields of Klei's symbol slot that nothing reads (SymbolInstanceGpuData.unused = 1 by
	/// default, unused2 = 0): .unused = 1 + dx, .unused2 = dy, then Klei's own MarkDirty, so Klei's upload
	/// in <c>KAnimBatch</c> carries it. The variant reads (unused - 1, unused2): 0 for every unbound part.</item>
	/// <item>Rotation and stretch go in a side texture per batch (one RGBAFloat texel per symbol, (cos - 1, sin,
	/// sx - 1, sy - 1), same index scheme as Klei's symbol slots), made by a postfix on KAnimBatch.Init, filled by a
	/// postfix on KAnimBatch.WriteSymbolInstanceData with the same (owner, version) slot check Klei uses, applied by a
	/// postfix on KAnimBatch.UpdateDirty and destroyed with DestroyTex. KANIM2_XFORM = 1 tells the variant to read it.</item>
	/// <item>KAnimBatchGroup.CreateMaterial and CreatePostProcesingMaterial: for a group in <see cref="groups"/>, the
	/// material's Klei shader becomes its port through <see cref="Rows"/> (Klei/BatchedAnimation for Default, Placer and
	/// DefaultInsideVistas; Klei/BatchedAnimationShine for Shine; Klei/BatchedAnimationPstTemperature for the
	/// temperature-overlay material), each row keeping the material values Klei set. Any other shader stays Klei's.
	/// A port missing from the bundle or unsupported logs KANIM2-ERROR once per shader and leaves Klei's.</item>
	/// </list>
	/// Only the batch groups of kanim2 files that declare one of the three properties are touched; every other group,
	/// vanilla or kanim2, keeps Klei's 8-float layout, Klei's shader and no side texture. Klei's code is not changed.
	/// A file whose reload (Kanim2LoaderReload) adds a transform binding it did not have at boot needs a relaunch.
	/// </summary>
	internal static class Kanim2Xform
	{
		internal const string VariantName = "OniFramework/Kanim2BatchedAnimation";
		internal const string ShineName = "OniFramework/Kanim2BatchedAnimationShine";
		internal const string PstName = "OniFramework/Kanim2BatchedAnimationPstTemperature";

		private static readonly int PropTex = Shader.PropertyToID("symbolXformTex");
		private static readonly int PropSize = Shader.PropertyToID("SYMBOL_XFORM_TEXTURE_SIZE");
		private static readonly int PropOn = Shader.PropertyToID("KANIM2_XFORM");
		private static readonly string[] KeptFloats =
			{ "SYMBOLS_PER_BUILD", "ANIM_TEXTURE_START_OFFSET", "SYMBOL_OVERRIDES_PER_BUILD", "_StencilRef", "_StencilComp", "_StencilPass" };

		/// <summary>One swap: Klei's shader name, its port, the colours kept beside <see cref="KeptFloats"/>, and the
		/// port once loaded (Tried: the load ran, so a missing port logs once).</summary>
		private sealed class Row
		{
			internal readonly string Klei, Port;
			internal readonly string[] KeptColours;
			internal Shader Shader;
			internal bool Tried;

			internal Row(string klei, string port, params string[] keptColours)
			{
				Klei = klei;
				Port = port;
				KeptColours = keptColours;
			}
		}

		/// <summary>The swap table: KAnimBatchGroup.CreateMaterial reaches the first two,
		/// CreatePostProcesingMaterial the third.</summary>
		private static readonly Row[] Rows =
		{
			new Row("Klei/BatchedAnimation", VariantName),
			new Row("Klei/BatchedAnimationShine", ShineName, "_ShineColour"),
			new Row("Klei/BatchedAnimationPstTemperature", PstName),
		};

		/// <summary>Batch group ids (HashedString of the GroupFile id) of kanim2 files with a transform binding.</summary>
		private static readonly HashSet<HashedString> groups = new HashSet<HashedString>();

		private sealed class Side
		{
			internal Texture2D Tex;
			internal int PerInstance;
			internal object[] Owner;
			internal int[] Version;
			internal bool Dirty;
		}

		/// <summary>Rotation / stretch of one controller's symbols, keyed by its SymbolInstanceGpuData (a new one comes
		/// with every LoadAnims that changes the group, so the block resets exactly when Klei's slot block does).</summary>
		internal sealed class Block
		{
			internal float[] Data;
			internal int Version = 1;
		}

		private static readonly ConditionalWeakTable<KAnimBatch, Side> sides = new ConditionalWeakTable<KAnimBatch, Side>();
		private static readonly ConditionalWeakTable<SymbolInstanceGpuData, Block> blocks = new ConditionalWeakTable<SymbolInstanceGpuData, Block>();

		private static AccessTools.FieldRef<SymbolInstanceGpuData, SymbolInstanceGpuData.SymbolInstanceToByteConverter> converter;
		private static AccessTools.FieldRef<SymbolInstanceGpuData, int> symbolCount;
		private static Action<SymbolInstanceGpuData> markDirty;
		private static bool installed, ready;

		/// <summary>Side texture uploads (Texture2D.Apply) made.</summary>
		internal static long Applies { get; private set; }

		/// <summary>Side texture texels and slot offset pairs that changed value.</summary>
		internal static long XformWrites { get; private set; }

		/// <summary>Materials whose shader was swapped to a port (all rows).</summary>
		internal static int MaterialSwaps { get; private set; }

		/// <summary>Side textures alive now.</summary>
		internal static int SideTextures { get; private set; }

		/// <summary>Batch groups registered for the variant.</summary>
		internal static int GroupCount => groups.Count;

		internal static bool IsGroup(HashedString id)
		{
			return groups.Contains(id);
		}

		/// <summary>Called by the loader for each registered kanim2 file with the batch group id it went into.</summary>
		internal static void AddFile(string groupId, Kanim2File doc)
		{
			if (doc == null || doc.Binds == null)
			{
				return;
			}
			bool any = false;
			foreach (Kanim2Bind b in doc.Binds)
			{
				if (b.Property == "offset" || b.Property == "rotation" || b.Property == "stretch")
				{
					any = true;
					break;
				}
			}
			if (!any)
			{
				return;
			}
			groups.Add(new HashedString(groupId));
			Install();
		}

		private static void Install()
		{
			if (installed)
			{
				return;
			}
			installed = true;
			try
			{
				converter = AccessTools.FieldRefAccess<SymbolInstanceGpuData, SymbolInstanceGpuData.SymbolInstanceToByteConverter>("symbolInstancesConverter");
				symbolCount = AccessTools.FieldRefAccess<SymbolInstanceGpuData, int>("symbolCount");
				markDirty = AccessTools.MethodDelegate<Action<SymbolInstanceGpuData>>(AccessTools.Method(typeof(SymbolInstanceGpuData), "MarkDirty"));
			}
			catch (Exception e)
			{
				FrameworkLog.Error("KANIM2-ERROR Kanim2Xform: a SymbolInstanceGpuData member does not resolve (" + e.Message +
					"); offset / rotation / stretch bindings are off");
				return;
			}
			string owner = PatchTable.OwnerOf(typeof(Kanim2Xform).Assembly);
			bool ok = PatchTable.Declare(owner, typeof(KAnimBatch), nameof(KAnimBatch.Init), null, PatchKind.Postfix,
					typeof(Kanim2Xform), nameof(InitPostfix), PatchFlags.Lazy)
				& PatchTable.Declare(owner, typeof(KAnimBatch), "WriteSymbolInstanceData", null, PatchKind.Postfix,
					typeof(Kanim2Xform), nameof(WriteSymbolInstanceDataPostfix), PatchFlags.Lazy)
				& PatchTable.Declare(owner, typeof(KAnimBatch), nameof(KAnimBatch.UpdateDirty), null, PatchKind.Postfix,
					typeof(Kanim2Xform), nameof(UpdateDirtyPostfix), PatchFlags.Lazy)
				& PatchTable.Declare(owner, typeof(KAnimBatch), nameof(KAnimBatch.DestroyTex), null, PatchKind.Postfix,
					typeof(Kanim2Xform), nameof(DestroyTexPostfix), PatchFlags.Lazy)
				& PatchTable.Declare(owner, typeof(KAnimBatchGroup), "CreateMaterial", null, PatchKind.Postfix,
					typeof(Kanim2Xform), nameof(CreateMaterialPostfix), PatchFlags.Lazy)
				& PatchTable.Declare(owner, typeof(KAnimBatchGroup), "CreatePostProcesingMaterial", null, PatchKind.Postfix,
					typeof(Kanim2Xform), nameof(CreateMaterialPostfix), PatchFlags.Lazy);
			if (!ok)
			{
				FrameworkLog.Error("KANIM2-ERROR Kanim2Xform: a batch patch did not apply (patch table MISSING above); " +
					"offset / rotation / stretch bindings are off");
				return;
			}
			ready = true;
		}

		// ================================================================== writes (Kanim2Bound)

		/// <summary>Offset of symbol slot <paramref name="symbol"/> in symbol-local units. True when it changed.</summary>
		internal static bool SetOffset(SymbolInstanceGpuData gpu, int symbol, float dx, float dy)
		{
			if (!ready || gpu == null || symbol < 0 || symbol >= symbolCount(gpu))
			{
				return false;
			}
			SymbolInstanceGpuData.SymbolInstance[] slots = converter(gpu).symbolInstances;
			float z = 1f + dx;
			if (slots[symbol].unused == z && slots[symbol].unused2 == dy)
			{
				return false;
			}
			slots[symbol].unused = z;
			slots[symbol].unused2 = dy;
			markDirty(gpu);
			XformWrites++;
			return true;
		}

		/// <summary>Rotation (degrees, counter-clockwise) of symbol <paramref name="symbol"/>. True when it changed.</summary>
		internal static bool SetRotation(SymbolInstanceGpuData gpu, int symbol, float degrees)
		{
			double r = degrees * (Math.PI / 180.0);
			// Exact identity at 0 (cos - 1 = 0, sin = 0), and exact quarter turns, so a reset returns the same bits.
			float c1, s;
			float q = degrees / 90f;
			if (q == (float)Math.Round(q))
			{
				int k = (((int)Math.Round(q)) % 4 + 4) % 4;
				c1 = k == 0 ? 0f : k == 2 ? -2f : -1f;
				s = k == 1 ? 1f : k == 3 ? -1f : 0f;
			}
			else
			{
				c1 = (float)(Math.Cos(r) - 1.0);
				s = (float)Math.Sin(r);
			}
			return SetTexel(gpu, symbol, 0, c1, s);
		}

		/// <summary>Stretch (sx, sy) of symbol <paramref name="symbol"/>, on top of Klei's uniform scale.</summary>
		internal static bool SetStretch(SymbolInstanceGpuData gpu, int symbol, float sx, float sy)
		{
			return SetTexel(gpu, symbol, 2, sx - 1f, sy - 1f);
		}

		private static bool SetTexel(SymbolInstanceGpuData gpu, int symbol, int lane, float a, float b)
		{
			if (!ready || gpu == null || symbol < 0)
			{
				return false;
			}
			int n = symbolCount(gpu);
			if (symbol >= n)
			{
				return false;
			}
			Block block = blocks.GetValue(gpu, g => new Block { Data = new float[n * 4] });
			int at = symbol * 4 + lane;
			if (block.Data[at] == a && block.Data[at + 1] == b)
			{
				return false;
			}
			block.Data[at] = a;
			block.Data[at + 1] = b;
			block.Version++;
			// Klei uploads a controller's slots only when SymbolInstanceGpuData.version moved; bump it so the
			// WriteSymbolInstanceData postfix below runs for this controller.
			markDirty(gpu);
			XformWrites++;
			return true;
		}

		// ================================================================== batch patches

		private static void InitPostfix(KAnimBatch __instance)
		{
			KAnimBatchGroup group = __instance.group;
			if (group == null || !groups.Contains(group.batchID) || __instance.matProperties == null || group.data == null)
			{
				return;
			}
			if (!sides.TryGetValue(__instance, out Side side))
			{
				int per = group.data.maxSymbolsPerBuild;
				int count = Math.Max(1, per * group.maxGroupSize);
				Vector2I size = KAnimBatchGroup.GetBestTextureSize(count);
				var tex = new Texture2D(size.x, size.y, TextureFormat.RGBAFloat, mipChain: false)
				{
					name = "Kanim2XformTex:" + group.batchID,
					wrapMode = TextureWrapMode.Clamp,
					filterMode = FilterMode.Point,
					anisoLevel = 0
				};
				NativeArray<float> raw = tex.GetRawTextureData<float>();
				for (int i = 0; i < raw.Length; i++)
				{
					raw[i] = 0f;
				}
				tex.Apply(false);
				Applies++;
				side = new Side { Tex = tex, PerInstance = per, Owner = new object[group.maxGroupSize], Version = new int[group.maxGroupSize] };
				sides.Add(__instance, side);
				SideTextures++;
			}
			Vector2I ms = MathUtil.PowerOfTwoToMaskAndShift(side.Tex.width);
			__instance.matProperties.SetTexture(PropTex, side.Tex);
			__instance.matProperties.SetVector(PropSize, new Vector4(side.Tex.texelSize.x, side.Tex.texelSize.y, ms.x, ms.y));
			__instance.matProperties.SetFloat(PropOn, 1f);
		}

		private static void WriteSymbolInstanceDataPostfix(KAnimBatch __instance, int index, KAnimConverter.IAnimConverter controller)
		{
			if (!sides.TryGetValue(__instance, out Side side) || index < 0 || index >= side.Owner.Length || controller == null)
			{
				return;
			}
			SymbolInstanceGpuData gpu = controller.symbolInstanceGpuData;
			Block block = null;
			if (gpu != null)
			{
				blocks.TryGetValue(gpu, out block);
			}
			int version = block?.Version ?? 0;
			if (ReferenceEquals(side.Owner[index], gpu) && side.Version[index] == version)
			{
				return;
			}
			side.Owner[index] = gpu;
			side.Version[index] = version;
			NativeArray<float> raw = side.Tex.GetRawTextureData<float>();
			int start = index * side.PerInstance * 4;
			int len = side.PerInstance * 4;
			for (int i = 0; i < len; i++)
			{
				raw[start + i] = block != null && i < block.Data.Length ? block.Data[i] : 0f;
			}
			side.Dirty = true;
		}

		private static void UpdateDirtyPostfix(KAnimBatch __instance)
		{
			if (sides.TryGetValue(__instance, out Side side) && side.Dirty)
			{
				side.Tex.Apply(false);
				side.Dirty = false;
				Applies++;
			}
		}

		private static void DestroyTexPostfix(KAnimBatch __instance)
		{
			if (sides.TryGetValue(__instance, out Side side))
			{
				sides.Remove(__instance);
				UnityEngine.Object.Destroy(side.Tex);
				SideTextures--;
			}
		}

		/// <summary>Postfix on KAnimBatchGroup.CreateMaterial and CreatePostProcesingMaterial (both return the new
		/// material): swaps a kanim2 transform group's Klei shader to its port.</summary>
		private static void CreateMaterialPostfix(KAnimBatchGroup __instance, Material __result)
		{
			if (__result == null || __result.shader == null || !groups.Contains(__instance.batchID))
			{
				return;
			}
			string name = __result.shader.name;
			Row row = null;
			for (int r = 0; r < Rows.Length; r++)
			{
				if (Rows[r].Klei == name)
				{
					row = Rows[r];
					break;
				}
			}
			if (row == null)
			{
				return;
			}
			if (!row.Tried)
			{
				row.Tried = true;
				row.Shader = ShaderBundles.LoadFramework(row.Port);
				if (row.Shader == null || !row.Shader.isSupported)
				{
					FrameworkLog.Error("KANIM2-ERROR Kanim2Xform: shader " + row.Port + (row.Shader == null ? " is not in the framework bundle" :
						" is not supported here") + "; kanim2 offset / rotation / stretch do not draw through " + row.Klei + " (Klei's shader stays)");
					row.Shader = null;
				}
			}
			if (row.Shader == null)
			{
				return;
			}
			var kept = new float[KeptFloats.Length];
			for (int i = 0; i < KeptFloats.Length; i++)
			{
				kept[i] = __result.HasProperty(KeptFloats[i]) ? __result.GetFloat(KeptFloats[i]) : 0f;
			}
			var keptColours = new Color[row.KeptColours.Length];
			for (int i = 0; i < keptColours.Length; i++)
			{
				keptColours[i] = __result.GetColor(row.KeptColours[i]);
			}
			__result.shader = row.Shader;
			for (int i = 0; i < KeptFloats.Length; i++)
			{
				__result.SetFloat(KeptFloats[i], kept[i]);
			}
			for (int i = 0; i < keptColours.Length; i++)
			{
				__result.SetColor(row.KeptColours[i], keptColours[i]);
			}
			MaterialSwaps++;
			FrameworkLog.Info("KANIM2-XFORM material " + __result.name + " " + row.Klei + " -> " + row.Port);
		}
	}
}
