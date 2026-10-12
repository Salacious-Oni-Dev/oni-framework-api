using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// THE LOOK OF A <see cref="DepthBox"/>.
	///
	/// DepthBox keeps the room's data: its cells (<see cref="DepthBox.Area"/>), who is in it and
	/// where (<see cref="DepthBox.Occupants"/>, <see cref="DepthBox.Spots"/>), re-placed every
	/// <see cref="DepthBox.ReplaceSeconds"/>. This draws it with the framework shader
	/// <c>OniFramework/DepthBox</c>: a box <c>Area.width</c> cells deep in true one-point
	/// perspective, whose floor, ceiling and side walls are the touching tiles' own material
	/// textures carrying on into the depth, lit from the opening and black at the back; the
	/// occupants standing on its floor, smaller and darker with depth; and a cage front.
	///
	/// The parallax is the shader's: the vanishing point comes from where the box sits on screen,
	/// so nothing here runs per frame but three DrawMesh calls. The CPU work is a texture check
	/// once a sim second and an occupant mesh rebuilt when DepthBox re-places them.
	///
	/// Every DepthBox gets one automatically when the library's shader bundle holds the shader
	/// (<see cref="Loaded"/>); the box then stops drawing itself (<see cref="DepthBox.DrawSelf"/>).
	/// Without the bundle nothing attaches and DepthBox's own flat drawing stays.
	/// </summary>
	public sealed class DepthBoxLook : KMonoBehaviour, ISim1000ms
	{
		/// <summary>The shader's name in the library bundle.</summary>
		public const string ShaderName = "OniFramework/DepthBox";

		/// <summary>The library's own shader bundle, beside OniFramework.Library.dll (built by
		/// oni/tools/shader-build/build.sh), so the look needs no SimDLL framework installed.</summary>
		public const string LibraryBundle = "onilibrary-shaders";

		/// <summary>True once the shader loaded; boxes spawned after that get the look.</summary>
		public static bool Loaded { get; private set; }

		/// <summary>The back face's size as a fraction of the opening (mockup A: 0.40).</summary>
		public float BackScale = 0.40f;

		/// <summary>How far the back face slides, in cells, when the box is at the screen edge.</summary>
		public float Shift = 0.75f;

		/// <summary>Light falloff from the opening, in cells.</summary>
		public float Lambda = 0.95f;

		/// <summary>Light that reaches everywhere inside, 0..1.</summary>
		public float Ambient = 0f;

		/// <summary>The pool of light on the floor just inside the opening, 0..1.</summary>
		public float Pool = 0.35f;

		/// <summary>The back face's light, 0..1 (A: black).</summary>
		public float BackLevel = 0f;

		/// <summary>Brightness with no world light at the opening (1 = mockup A; ONI draws unlit tiles at full brightness).</summary>
		public float UnlitLevel = 1f;

		/// <summary>Extra brightness in full world light.</summary>
		public float LitBoost = 0.4f;

		/// <summary>How much further the falloff reaches in full world light (1 = twice as far).</summary>
		public float LitReach = 1f;

		/// <summary>Vertical bars in the cage front (drawn when <see cref="DepthBox.Bars"/>).</summary>
		public int BarCount = 6;

		/// <summary>
		/// A part of the opening that something in front covers, in cells from the
		/// opening's bottom-left: occupants that would stand hidden behind it are moved to its side.
		/// The default is the Kennel's doorway (bottom-centre cell); zero width turns it off.
		/// </summary>
		public Rect FrontClear = new Rect(1.1f, 0f, 0.8f, 0.9f);

		/// <summary>Frames this look has drawn (rig counter).</summary>
		public int DrawnFrames { get; private set; }

		/// <summary>Occupant sprites in the last occupant rebuild (rig counter).</summary>
		public int DrawnOccupants { get; private set; }

		private static Shader shader;
		private static bool tried;
		private static Material boxMaterial, occupantMaterial, barsMaterial;

		private DepthBox box;
		private Mesh boxMesh, barsMesh;
		private readonly Dictionary<Texture, Mesh> occupantMeshes = new Dictionary<Texture, Mesh>();
		private readonly Dictionary<Texture, MaterialPropertyBlock> occupantBlocks = new Dictionary<Texture, MaterialPropertyBlock>();
		private MaterialPropertyBlock block;
		private readonly Texture[] faceTextures = new Texture[4];
		private Vector4 faceScales = new Vector4(10f, 10f, 10f, 10f);
		private int placements = -1, occupantCount = -1;
		private float zBox, zOccupants, zBars;

		/// <summary>Called once from the library's OnLoad.</summary>
		internal static void Install()
		{
			DepthBox.Spawned += OnBoxSpawned;
		}

		private static void OnBoxSpawned(DepthBox box)
		{
			if (!EnsureShader())
			{
				return;
			}
			box.gameObject.AddOrGet<DepthBoxLook>();
			box.DrawSelf = false;
		}

		private static bool EnsureShader()
		{
			if (!tried)
			{
				tried = true;
				shader = ShaderBundles.Load(Path.GetDirectoryName(typeof(DepthBoxLook).Assembly.Location),
					LibraryBundle, ShaderName);
				if (shader == null)
				{
					FrameworkLog.Warn("DepthBoxLook: " + ShaderName + " did not load (see the ShaderBundles line above); "
						+ "DepthBox keeps its own flat drawing until the game restarts.");
				}
				else
				{
					boxMaterial = NewMaterial(0f, 3500);
					occupantMaterial = NewMaterial(1f, 3500);
					barsMaterial = NewMaterial(2f, 3500);
					Loaded = true;
				}
			}
			return Loaded;
		}

		private static Material NewMaterial(float mode, int queue)
		{
			Material m = new Material(shader) { renderQueue = queue, name = "DepthBoxLook" + mode };
			m.SetFloat("_Mode", mode);
			return m;
		}

		protected override void OnSpawn()
		{
			base.OnSpawn();
			box = GetComponent<DepthBox>();
			if (box == null || !Loaded)
			{
				enabled = false;
				return;
			}
			box.DrawSelf = false;
			float back = Grid.GetLayerZ(Grid.SceneLayer.Backwall), gas = Grid.GetLayerZ(Grid.SceneLayer.Gas);
			zBox = Mathf.Lerp(back, gas, 0.2f);
			zOccupants = Mathf.Lerp(back, gas, 0.5f);
			zBars = Mathf.Lerp(back, gas, 0.8f);
			Extents a = box.Area;
			boxMesh = OpeningQuad(a, zBox, "DepthBoxLook");
			barsMesh = OpeningQuad(a, zBars, "DepthBoxLookBars");
			block = new MaterialPropertyBlock();
			Sim1000ms(0f);
		}

		protected override void OnCleanUp()
		{
			if (boxMesh != null) Object.Destroy(boxMesh);
			if (barsMesh != null) Object.Destroy(barsMesh);
			foreach (Mesh m in occupantMeshes.Values) Object.Destroy(m);
			base.OnCleanUp();
		}

		/// <summary>Re-reads the touching tiles' textures, so a dug or built neighbour shows.</summary>
		public void Sim1000ms(float dt)
		{
			if (box == null || block == null)
			{
				return;
			}
			Extents a = box.Area;
			int x0 = a.x, y0 = a.y, w = a.width, h = a.height;
			// Each face carries on what borders the opening on its side, OUTSIDE the box (since library 1.3;
			// before, a face took the backwall under the opening's edge): the floor the
			// cell below, the ceiling the cell above, the walls the cells left and right. A solid tile
			// there shows its element's texture; otherwise a backwall building there shows its own
			// sprite; otherwise the floor's material, then the box's own element.
			int[] edges =
			{
				Grid.XYToCell(x0 + w / 2, y0 - 1),
				Grid.XYToCell(x0 + w / 2, y0 + h),
				Grid.XYToCell(x0 - 1, y0 + h / 2),
				Grid.XYToCell(x0 + w, y0 + h / 2),
			};
			Material floor = TileMaterial(edges[0]) ?? OwnMaterial();
			Material[] faces =
			{
				floor,
				TileMaterial(edges[1]) ?? floor,
				TileMaterial(edges[2]) ?? floor,
				TileMaterial(edges[3]) ?? floor,
			};
			string[] names = { "_FloorTex", "_CeilTex", "_LeftTex", "_RightTex" };
			string[] rects = { "_FloorRect", "_CeilRect", "_LeftRect", "_RightRect" };
			string[] tints = { "_FloorTint", "_CeilTint", "_LeftTint", "_RightTint" };
			Vector4 tile = Vector4.zero;
			for (int k = 0; k < 4; k++)
			{
				if (!(Grid.IsValidCell(edges[k]) && Grid.Solid[edges[k]]) && BackwallSprite(edges[k], out Texture sprite, out Vector4 rect, out Color tint))
				{
					faceTextures[k] = sprite;
					tile[k] = 1f;
					block.SetVector(rects[k], rect);
					block.SetColor(tints[k], tint);
				}
				else
				{
					Texture t = faces[k] == null ? Texture2D.grayTexture
						: faces[k].HasProperty("_MainTex") ? faces[k].GetTexture("_MainTex") : faces[k].mainTexture;
					faceTextures[k] = t ?? Texture2D.grayTexture;
					faceScales[k] = faces[k] != null && faces[k].HasProperty("_WorldUVScale") ? faces[k].GetFloat("_WorldUVScale") : 10f;
					// The game's Substance shader multiplies the texture by the material's _ColourTint;
					// the shader does the same with this face's tint, then Substance's zone mix.
					block.SetColor(tints[k], faces[k] != null && faces[k].HasProperty("_ColourTint") ? faces[k].GetColor("_ColourTint") : Color.white);
				}
				block.SetTexture(names[k], faceTextures[k]);
			}
			block.SetVector("_FaceTile", tile);
			block.SetVector("_FaceUVScale", faceScales);
			block.SetVector("_Box", new Vector4(x0, y0, x0 + w, y0 + h));
			block.SetFloat("_Depth", w);
			block.SetFloat("_BackScale", BackScale);
			block.SetFloat("_Shift", Shift);
			block.SetFloat("_Lambda", Lambda);
			block.SetFloat("_Ambient", Ambient);
			block.SetFloat("_Pool", Pool);
			block.SetFloat("_BackLevel", BackLevel);
			block.SetFloat("_UnlitLevel", UnlitLevel);
			block.SetFloat("_LitBoost", LitBoost);
			block.SetFloat("_LitReach", LitReach);
			block.SetFloat("_Bars", BarCount);
			foreach (MaterialPropertyBlock b in occupantBlocks.Values)
			{
				CopyShared(b);
			}
		}

		private void LateUpdate()
		{
			if (box == null || boxMesh == null)
			{
				return;
			}
			if (box.Placements != placements || box.Occupants.Count != occupantCount)
			{
				RebuildOccupants();
			}
			Graphics.DrawMesh(boxMesh, Matrix4x4.identity, boxMaterial, 0, null, 0, block, false, false);
			foreach (KeyValuePair<Texture, Mesh> kv in occupantMeshes)
			{
				Graphics.DrawMesh(kv.Value, Matrix4x4.identity, occupantMaterial, 0, null, 0, occupantBlocks[kv.Key], false, false);
			}
			if (box.Bars)
			{
				Graphics.DrawMesh(barsMesh, Matrix4x4.identity, barsMaterial, 0, null, 0, block, false, false);
			}
			DrawnFrames++;
		}

		// One mesh per sprite texture. Each vertex carries the sprite's feet (POSITION), its corner
		// at full size (TEXCOORD1) and its depth in cells (TEXCOORD2); the shader projects them.
		private void RebuildOccupants()
		{
			placements = box.Placements;
			occupantCount = box.Occupants.Count;
			foreach (Mesh m in occupantMeshes.Values) Object.Destroy(m);
			occupantMeshes.Clear();
			DrawnOccupants = 0;
			IReadOnlyList<Sprite> sprites = box.Occupants;
			IReadOnlyList<Vector3> spots = box.Spots;
			if (sprites.Count == 0 || spots.Count != sprites.Count)
			{
				return;
			}
			Extents a = box.Area;
			float depthCells = a.width;
			Vector2[] floor = FloorLayout(a, sprites, spots);
			Dictionary<Texture, List<int>> byTexture = new Dictionary<Texture, List<int>>();
			for (int i = 0; i < sprites.Count; i++)
			{
				Texture t = sprites[i].texture;
				if (!byTexture.TryGetValue(t, out List<int> list))
				{
					byTexture[t] = list = new List<int>();
				}
				list.Add(i);
			}
			Bounds bounds = new Bounds(new Vector3(a.x + a.width * 0.5f, a.y + a.height * 0.5f, zOccupants),
				new Vector3(a.width, a.height, 1f));
			foreach (KeyValuePair<Texture, List<int>> kv in byTexture)
			{
				// Back to front, so nearer sprites cover further ones.
				kv.Value.Sort((p, q) => floor[q].y.CompareTo(floor[p].y));
				List<Vector3> v = new List<Vector3>();
				List<Vector2> uv = new List<Vector2>(), corner = new List<Vector2>(), depth = new List<Vector2>();
				List<int> tris = new List<int>();
				foreach (int i in kv.Value)
				{
					Sprite s = sprites[i];
					Rect r = s.textureRect;
					float aspect = r.height > 0 ? r.width / r.height : 1f;
					float sw = 0.95f * Mathf.Min(aspect, 1.6f), sh = sw / Mathf.Max(aspect, 0.01f);
					Vector3 feet = new Vector3(floor[i].x, a.y, zOccupants);
					float d = floor[i].y;
					float tw = s.texture.width, th = s.texture.height;
					int b = v.Count;
					Vector2[] c = { new Vector2(-sw / 2, 0f), new Vector2(sw / 2, 0f), new Vector2(sw / 2, sh), new Vector2(-sw / 2, sh) };
					// Half of them face the other way (DepthBox.FacesLeft): a UI sprite has one facing.
					float u0 = r.xMin / tw, u1 = r.xMax / tw;
					if (DepthBox.FacesLeft(box.Placements, i))
					{
						float swap = u0; u0 = u1; u1 = swap;
					}
					Vector2[] t = { new Vector2(u0, r.yMin / th), new Vector2(u1, r.yMin / th),
						new Vector2(u1, r.yMax / th), new Vector2(u0, r.yMax / th) };
					for (int k = 0; k < 4; k++)
					{
						v.Add(feet);
						uv.Add(t[k]);
						corner.Add(c[k]);
						depth.Add(new Vector2(d, 0f));
					}
					tris.Add(b); tris.Add(b + 2); tris.Add(b + 1);
					tris.Add(b); tris.Add(b + 3); tris.Add(b + 2);
					DrawnOccupants++;
				}
				Mesh m = new Mesh { name = "DepthBoxLookOccupants" };
				m.SetVertices(v);
				m.SetUVs(0, uv);
				m.SetUVs(1, corner);
				m.SetUVs(2, depth);
				m.SetTriangles(tris, 0);
				m.bounds = bounds;
				occupantMeshes[kv.Key] = m;
				if (!occupantBlocks.TryGetValue(kv.Key, out MaterialPropertyBlock ob))
				{
					occupantBlocks[kv.Key] = ob = new MaterialPropertyBlock();
					CopyShared(ob);
					ob.SetTexture("_MainTex", kv.Key);
				}
			}
		}

		// Where each occupant stands on the box floor: x on the opening plane (the shader projects
		// it), y = depth in cells. DepthBox's Spots.x is a flat-drawing position already pulled in
		// by depth, and projecting it again piled every occupant into the middle (0.1.5 run), so
		// only the order is taken from DepthBox: the occupants fill a jittered grid over the whole
		// floor, reshuffled on every re-placement, and any that would stand hidden behind
		// FrontClear move out to its nearer side.
		private Vector2[] FloorLayout(Extents a, IReadOnlyList<Sprite> sprites, IReadOnlyList<Vector3> spots)
		{
			int n = sprites.Count;
			float w = a.width, h = a.height, depth = a.width;
			float x0 = a.x, cx = a.x + w * 0.5f, cy = a.y + h * 0.5f;
			int cols = Mathf.Clamp(Mathf.RoundToInt(Mathf.Sqrt(n * w / depth)), 1, Mathf.Max(1, n));
			int rows = (n + cols - 1) / cols;
			float E = depth * BackScale / (1f - BackScale);
			var rng = new System.Random(box.Placements * 7919 + n);
			int[] order = new int[n];
			for (int i = 0; i < n; i++) order[i] = i;
			for (int i = n - 1; i > 0; i--)
			{
				int j = rng.Next(i + 1);
				(order[i], order[j]) = (order[j], order[i]);
			}
			Vector2[] result = new Vector2[n];
			float margin = 0.45f;
			for (int slot = 0; slot < n; slot++)
			{
				int i = order[slot];
				int r = slot / cols, c = slot % cols;
				float z = depth * (0.1f + 0.78f * (r + 0.2f + 0.6f * (float)rng.NextDouble()) / rows);
				float x = x0 + margin + (w - 2f * margin) * (c + 0.2f + 0.6f * (float)rng.NextDouble()) / cols;
				if (FrontClear.width > 0f)
				{
					// Drawn as if the box sat mid-screen; the parallax moves it by under a cell.
					float k = E / (E + z);
					Rect sr = sprites[i].textureRect;
					float aspect = sr.height > 0 ? sr.width / sr.height : 1f;
					float half = 0.95f * Mathf.Min(aspect, 1.6f) * 0.5f * k;
					float top = cy + (a.y - cy) * k + 0.95f * Mathf.Min(aspect, 1.6f) / Mathf.Max(aspect, 0.01f) * k;
					float xd = cx + (x - cx) * k;
					float l = x0 + FrontClear.xMin, rgt = x0 + FrontClear.xMax;
					if (top < a.y + FrontClear.yMax + 0.25f && xd + half > l && xd - half < rgt)
					{
						float target = xd < (l + rgt) * 0.5f ? l - half : rgt + half;
						x = Mathf.Clamp(cx + (target - cx) / k, x0 + margin, x0 + w - margin);
					}
				}
				result[i] = new Vector2(x, z);
			}
			return result;
		}

		private void CopyShared(MaterialPropertyBlock to)
		{
			to.SetVector("_Box", block.GetVector("_Box"));
			to.SetFloat("_Depth", block.GetFloat("_Depth"));
			to.SetFloat("_BackScale", BackScale);
			to.SetFloat("_Shift", Shift);
			to.SetFloat("_Lambda", Lambda);
			to.SetFloat("_Ambient", Ambient);
			to.SetFloat("_Pool", Pool);
			to.SetFloat("_UnlitLevel", UnlitLevel);
			to.SetFloat("_LitBoost", LitBoost);
			to.SetFloat("_LitReach", LitReach);
		}

		private static Mesh OpeningQuad(Extents a, float z, string name)
		{
			Mesh m = new Mesh { name = name };
			float x0 = a.x, y0 = a.y, x1 = a.x + a.width, y1 = a.y + a.height;
			m.SetVertices(new List<Vector3> { new Vector3(x0, y0, z), new Vector3(x1, y0, z), new Vector3(x1, y1, z), new Vector3(x0, y1, z) });
			m.SetUVs(0, new List<Vector2> { Vector2.zero, Vector2.right, Vector2.one, Vector2.up });
			m.SetTriangles(new[] { 0, 2, 1, 0, 3, 2 }, 0);
			m.RecalculateBounds();
			return m;
		}

		private static Material TileMaterial(int cell)
		{
			if (!Grid.IsValidCell(cell) || !Grid.Solid[cell])
			{
				return null;
			}
			Element e = Grid.Element[cell];
			return e != null && e.substance != null ? e.substance.material : null;
		}

		// Symbols a backwall kanim carries that are not its wall: the build-menu icon, the placement
		// ghost and AnimTileable's edge caps (AnimTileable.cs, hidden wherever a neighbour joins).
		// Both "ui" and "place" are larger than the body in walls_kanim and thermalblock_kanim, so a
		// largest-frame rule without this list drew the drywall's menu icon on every face.
		private static readonly KAnimHashedString[] NotTheWall =
		{
			new KAnimHashedString("ui"), new KAnimHashedString("place"),
			new KAnimHashedString("cap_left"), new KAnimHashedString("cap_left_fg"), new KAnimHashedString("cap_left_place"),
			new KAnimHashedString("cap_right"), new KAnimHashedString("cap_right_fg"), new KAnimHashedString("cap_right_place"),
			new KAnimHashedString("cap_top"), new KAnimHashedString("cap_top_fg"), new KAnimHashedString("cap_top_place"),
			new KAnimHashedString("cap_bottom"), new KAnimHashedString("cap_bottom_fg"), new KAnimHashedString("cap_bottom_place"),
		};

		// The backwall building on a cell (drywall, tempshift plate, any facade): its current kanim's
		// body symbol (the largest first frame once NotTheWall is skipped), its atlas texture, the
		// frame's rectangle from the sprite's bottom-left cut to the one cell at its centre, and the
		// building's tint. The frame is wider than its cell (wall_piece: 219 units against a 200-unit
		// cell, 1 / animScale): ~4 atlas px of see-through padding a side around a body that overlaps
		// its neighbour by under 1 px. Tiled uncut, the padding drew as black gaps between panels;
		// cut to the centred cell, the seams show the art's own ~2 px border, as the wall does.
		// The biome colour is the shader's.
		private bool BackwallSprite(int cell, out Texture tex, out Vector4 rect, out Color tint)
		{
			tex = null;
			rect = Vector4.zero;
			tint = Color.white;
			if (!Grid.IsValidCell(cell))
			{
				return false;
			}
			GameObject go = Grid.Objects[cell, (int)ObjectLayer.Backwall];
			if (go == null || go == gameObject)
			{
				return false;
			}
			KBatchedAnimController anim = go.GetComponent<KBatchedAnimController>();
			if (anim == null || anim.AnimFiles == null || anim.AnimFiles.Length == 0 || anim.AnimFiles[0] == null)
			{
				return false;
			}
			KAnimFileData data = anim.AnimFiles[0].GetData();
			KAnim.Build build = data != null ? data.build : null;
			if (build == null || build.symbols == null)
			{
				return false;
			}
			KBatchGroupData group = KAnimBatchManager.Instance().GetBatchGroupData(build.batchTag);
			if (group == null)
			{
				return false;
			}
			float best = 0f;
			KAnim.Build.SymbolFrameInstance frame = default;
			foreach (KAnim.Build.Symbol symbol in build.symbols)
			{
				if (symbol == null || symbol.numFrames <= 0 || symbol.frameLookup == null || symbol.GetFrameIdx(0) < 0
					|| System.Array.IndexOf(NotTheWall, symbol.hash) >= 0)
				{
					continue;
				}
				KAnim.Build.SymbolFrameInstance f = symbol.GetFrame(0, group);
				float area = Mathf.Abs((f.uvMax.x - f.uvMin.x) * (f.uvMax.y - f.uvMin.y));
				if (area > best)
				{
					best = area;
					frame = f;
				}
			}
			tex = best > 0f ? group.GetTexure(frame.buildImageIdx) : null;
			if (tex == null)
			{
				return false;
			}
			// uvMin is the sprite's top-left, uvMax its bottom-right (Klei's parser flips v).
			rect = new Vector4(frame.uvMin.x, frame.uvMax.y, frame.uvMax.x - frame.uvMin.x, frame.uvMin.y - frame.uvMax.y);
			float cellUnits = anim.animScale > 0f ? 1f / anim.animScale : 200f;
			Vector2 size = frame.bboxMax - frame.bboxMin;
			if (size.x > cellUnits)
			{
				float keep = rect.z * cellUnits / size.x;
				rect.x += (rect.z - keep) * 0.5f;
				rect.z = keep;
			}
			if (size.y > cellUnits)
			{
				float keep = rect.w * cellUnits / size.y;
				rect.y += (rect.w - keep) * 0.5f;
				rect.w = keep;
			}
			tint = anim.TintColour;
			return true;
		}

		private Material OwnMaterial()
		{
			PrimaryElement pe = GetComponent<PrimaryElement>();
			Element e = pe != null ? pe.Element : null;
			return e != null && e.substance != null ? e.substance.material : null;
		}
	}
}
