using System.Collections.Generic;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// A FAKE ROOM BEHIND THE 2D PLANE.
	///
	/// Put it on a building drawn at the backwall's depth (<c>Grid.SceneLayer.Backwall</c>) and it
	/// draws, over that building's cells, a box seen in
	/// one-point perspective: a back face and four walls that run from the building's edge to the
	/// back face. Each wall wears the texture of the real tile touching that edge
	/// (<c>element.substance.material</c>, the material vanilla's GroundRenderer draws tiles with),
	/// so the room reads as the surrounding rock carrying on backwards. Light is the cells' own
	/// <c>Grid.LightIntensity</c> at the opening, fading with depth (vertex colours, refreshed every
	/// second), so a lamp in front lights the mouth of the room and not its back.
	///
	/// On top: <see cref="SetOccupants"/> draws still sprites standing on the floor at random
	/// depths, smaller and darker further back, re-placed every <see cref="ReplaceSeconds"/>; and
	/// <see cref="Bars"/> draws a cage front over the whole opening.
	///
	/// All of it sits between the backwall layer and the gas layer, so the building's own
	/// foreground symbols (drawn at <c>BuildingBack</c>), every building, critter and duplicant
	/// stay in front. No shader of its own: a stock textured, vertex-coloured shader found by name
	/// (<see cref="ShaderNames"/>, first that exists). A sampler of Klei's screen-space
	/// <c>_LightBufferTex</c> would light it per pixel; that needs a bundle and is not this.
	/// </summary>
	public class DepthBox : KMonoBehaviour, ISim1000ms
	{
		/// <summary>Shaders tried in order; the first the player has is used.</summary>
		public static readonly string[] ShaderNames = { "Sprites/Default", "UI/Default", "Unlit/Transparent" };

		/// <summary>The back face's inset from each side, as a fraction of the box (0.3 reads as
		/// about as deep as the box is wide).</summary>
		public float Inset = 0.3f;

		/// <summary>How far the back face slides per cell of camera offset from the box's centre
		/// Opposite to the camera, like looking through a window; occupants slide by
		/// their depth. Clamped so the back face never leaves the opening. 0 turns it off.</summary>
		public float Parallax = 0.06f;

		/// <summary>The near edge round the opening, in cells: the only part drawn with
		/// thickness. Walls, floor and ceiling inside it are thin, shaded inner faces.</summary>
		public float Lip = 0.12f;

		/// <summary>Draw cage bars over the opening.</summary>
		public bool Bars = true;

		/// <summary>Seconds between re-placing the occupant sprites.</summary>
		public float ReplaceSeconds = 5f;

		/// <summary>Lux at which the opening is fully lit.</summary>
		public float FullLux = 1500f;

		/// <summary>Light the room keeps with no lamp at all, 0..1.</summary>
		public float Ambient = 0.12f;

		/// <summary>The shader in use, or null when none of <see cref="ShaderNames"/> exists.</summary>
		public static Shader Shader { get; private set; }

		/// <summary>How many occupant sprites were drawn last frame (for a rig).</summary>
		public int DrawnOccupants { get; private set; }

		/// <summary>Frames the box has been drawn (for a rig).</summary>
		public int DrawnFrames { get; private set; }

		/// <summary>Times the occupants were placed afresh (for a rig: they move every ReplaceSeconds).</summary>
		public int Placements { get; private set; }

		/// <summary>False issues no <c>Graphics.DrawMesh</c>: another component draws the
		/// room from <see cref="Area"/>, <see cref="Occupants"/> and <see cref="Spots"/>. Placement
		/// still runs on schedule; <see cref="DrawnFrames"/> and <see cref="DrawnOccupants"/> stay 0.</summary>
		public bool DrawSelf = true;

		/// <summary>The box in cells: the building's extents.</summary>
		public Extents Area => area;

		/// <summary>The sprites standing in the room, same index as <see cref="Spots"/>.</summary>
		public IReadOnlyList<Sprite> Occupants => occupants;

		/// <summary>Where each occupant stands: x and floor y in world units, z = depth
		/// 0 (opening) .. 1 (back face). Re-rolled on every <see cref="Placements"/> step.</summary>
		public IReadOnlyList<Vector3> Spots => spots;

		/// <summary>Raised at the end of every DepthBox's OnSpawn, so a drawing component
		/// can attach itself without DepthBox knowing its type.</summary>
		public static event System.Action<DepthBox> Spawned;

		private static Material barsMaterial;
		private static Material plainMaterial;
		private static readonly Dictionary<Texture, Material> byTexture = new Dictionary<Texture, Material>();

		private Extents area;
		private Mesh boxMesh, barsMesh;
		private readonly Dictionary<Texture, Mesh> occupantDraws = new Dictionary<Texture, Mesh>();
		private const int Faces = 9; // 0 back, 1 floor, 2 ceiling, 3 left, 4 right, 5-8 lip bottom/top/left/right
		private Material[] wallMaterials = new Material[Faces];
		// Vertices before the camera shift, and how far each one moves with it (0 at the opening, 1 at the back).
		private Vector3[] boxBase = new Vector3[0], boxNow = new Vector3[0];
		private float[] boxDepth = new float[0];
		private readonly Dictionary<Mesh, KeyValuePair<Vector3[], float[]>> occupantBase = new Dictionary<Mesh, KeyValuePair<Vector3[], float[]>>();
		private Vector2 shift = new Vector2(float.NaN, float.NaN);
		private readonly List<Sprite> occupants = new List<Sprite>();
		private readonly List<Vector3> spots = new List<Vector3>();
		private float nextPlace;
		private float zBox, zOccupants, zBars;

		/// <summary>Sets the sprites standing in the room (null or empty clears them).</summary>
		public void SetOccupants(IList<Sprite> sprites)
		{
			occupants.Clear();
			if (sprites != null)
			{
				foreach (Sprite s in sprites)
				{
					if (s != null)
					{
						occupants.Add(s);
					}
				}
			}
			if (spots.Count != occupants.Count)
			{
				nextPlace = 0f;
			}
		}

		protected override void OnSpawn()
		{
			base.OnSpawn();
			Building b = GetComponent<Building>();
			Grid.CellToXY(Grid.PosToCell(this), out int ox, out int oy);
			area = b != null ? b.GetExtents() : new Extents(ox, oy, 1, 1);
			float back = Grid.GetLayerZ(Grid.SceneLayer.Backwall), gas = Grid.GetLayerZ(Grid.SceneLayer.Gas);
			zBox = Mathf.Lerp(back, gas, 0.2f);
			zOccupants = Mathf.Lerp(back, gas, 0.5f);
			zBars = Mathf.Lerp(back, gas, 0.8f);
			EnsureShader();
			boxMesh = new Mesh { name = "DepthBox" };
			barsMesh = new Mesh { name = "DepthBoxBars" };
			Sim1000ms(0f);
			Spawned?.Invoke(this);
		}

		protected override void OnCleanUp()
		{
			if (boxMesh != null) Object.Destroy(boxMesh);
			foreach (Mesh m in occupantDraws.Values) Object.Destroy(m);
			if (barsMesh != null) Object.Destroy(barsMesh);
			base.OnCleanUp();
		}

		private static void EnsureShader()
		{
			if (Shader != null)
			{
				return;
			}
			foreach (string name in ShaderNames)
			{
				Shader = Shader.Find(name);
				if (Shader != null)
				{
					FrameworkLog.Info("DepthBox: drawing with shader " + name);
					break;
				}
			}
			if (Shader == null)
			{
				FrameworkLog.Warn("DepthBox: none of " + string.Join(", ", ShaderNames) + " exists; nothing will draw");
				return;
			}
			plainMaterial = NewMaterial(Texture2D.whiteTexture);
			barsMaterial = NewMaterial(MakeBarsTexture());
			barsMaterial.mainTexture.wrapMode = TextureWrapMode.Repeat;
		}

		private static Material NewMaterial(Texture tex)
		{
			// Klei's anims are Transparent+500 with ZWrite off; on the same queue Unity sorts by
			// distance, so a box at the backwall's depth draws before everything in front of it.
			Material m = new Material(Shader) { renderQueue = 3500, mainTexture = tex };
			return m;
		}

		private static Material ForTexture(Texture tex)
		{
			if (tex == null)
			{
				return plainMaterial;
			}
			if (!byTexture.TryGetValue(tex, out Material m))
			{
				m = NewMaterial(tex);
				byTexture[tex] = m;
			}
			return m;
		}

		/// <summary>Walls from the touching tiles, light from the cells. Once a second.</summary>
		public void Sim1000ms(float dt)
		{
			if (Shader == null || boxMesh == null)
			{
				return;
			}
			int x0 = area.x, y0 = area.y, w = area.width, h = area.height;
			// Outer rectangle (the opening), the lip's inner edge, and the back face, world units.
			Vector2 o0 = new Vector2(x0, y0), o1 = new Vector2(x0 + w, y0 + h);
			Vector2 p0 = o0 + new Vector2(Lip, Lip), p1 = o1 - new Vector2(Lip, Lip);
			Vector2 i0 = o0 + new Vector2(w * Inset, h * Inset), i1 = o1 - new Vector2(w * Inset, h * Inset);
			float lBottom = Lux(x0 + w / 2, y0), lTop = Lux(x0 + w / 2, y0 + h - 1);
			float lLeft = Lux(x0, y0 + h / 2), lRight = Lux(x0 + w - 1, y0 + h / 2);
			float lMid = (lBottom + lTop + lLeft + lRight) * 0.25f;
			float deep = 0.22f;

			List<Vector3> v = new List<Vector3>();
			List<Vector2> uv = new List<Vector2>();
			List<Color> c = new List<Color>();
			List<float> depth = new List<float>();
			List<int>[] tris = new List<int>[Faces];
			for (int k = 0; k < Faces; k++)
			{
				tris[k] = new List<int>();
			}
			// Inner faces: no texture, so no slab; the shading alone says floor, wall, ceiling.
			Quad(v, uv, c, tris[0], new Vector2(i0.x, i0.y), new Vector2(i1.x, i0.y), new Vector2(i1.x, i1.y), new Vector2(i0.x, i1.y),
				Shade(lMid * deep * 0.5f), Shade(lMid * deep * 0.5f), Shade(lMid * deep * 0.5f), Shade(lMid * deep * 0.5f), w, h);
			depth.AddRange(new[] { 1f, 1f, 1f, 1f });
			Quad(v, uv, c, tris[1], new Vector2(p0.x, p0.y), new Vector2(p1.x, p0.y), new Vector2(i1.x, i0.y), new Vector2(i0.x, i0.y),
				Shade(lBottom * 0.8f), Shade(lBottom * 0.8f), Shade(lBottom * deep), Shade(lBottom * deep), w, 1.5f);
			depth.AddRange(new[] { 0f, 0f, 1f, 1f });
			Quad(v, uv, c, tris[2], new Vector2(i0.x, i1.y), new Vector2(i1.x, i1.y), new Vector2(p1.x, p1.y), new Vector2(p0.x, p1.y),
				Shade(lTop * deep * 0.6f), Shade(lTop * deep * 0.6f), Shade(lTop * 0.5f), Shade(lTop * 0.5f), w, 1.5f);
			depth.AddRange(new[] { 1f, 1f, 0f, 0f });
			Quad(v, uv, c, tris[3], new Vector2(p0.x, p0.y), new Vector2(i0.x, i0.y), new Vector2(i0.x, i1.y), new Vector2(p0.x, p1.y),
				Shade(lLeft * 0.65f), Shade(lLeft * deep * 0.8f), Shade(lLeft * deep * 0.8f), Shade(lLeft * 0.65f), 1.5f, h);
			depth.AddRange(new[] { 0f, 1f, 1f, 0f });
			Quad(v, uv, c, tris[4], new Vector2(i1.x, i0.y), new Vector2(p1.x, p0.y), new Vector2(p1.x, p1.y), new Vector2(i1.x, i1.y),
				Shade(lRight * deep * 0.8f), Shade(lRight * 0.65f), Shade(lRight * 0.65f), Shade(lRight * deep * 0.8f), 1.5f, h);
			depth.AddRange(new[] { 1f, 0f, 0f, 1f });
			// The lip: the cut edge of the surrounding rock, the one place with thickness.
			Quad(v, uv, c, tris[5], o0, new Vector2(o1.x, o0.y), new Vector2(p1.x, p0.y), p0,
				Shade(lBottom), Shade(lBottom), Shade(lBottom * 0.7f), Shade(lBottom * 0.7f), w, Lip);
			Quad(v, uv, c, tris[6], new Vector2(p0.x, p1.y), p1, o1, new Vector2(o0.x, o1.y),
				Shade(lTop * 0.7f), Shade(lTop * 0.7f), Shade(lTop), Shade(lTop), w, Lip);
			Quad(v, uv, c, tris[7], o0, p0, new Vector2(p0.x, p1.y), new Vector2(o0.x, o1.y),
				Shade(lLeft), Shade(lLeft * 0.7f), Shade(lLeft * 0.7f), Shade(lLeft), Lip, h);
			Quad(v, uv, c, tris[8], new Vector2(p1.x, p0.y), new Vector2(o1.x, o0.y), o1, p1,
				Shade(lRight * 0.7f), Shade(lRight), Shade(lRight), Shade(lRight * 0.7f), Lip, h);
			for (int k = 0; k < 16; k++)
			{
				depth.Add(0f);
			}
			for (int k = 0; k < v.Count; k++)
			{
				v[k] = new Vector3(v[k].x, v[k].y, zBox);
			}
			boxBase = v.ToArray();
			boxNow = v.ToArray();
			boxDepth = depth.ToArray();
			boxMesh.Clear();
			boxMesh.subMeshCount = Faces;
			boxMesh.vertices = boxNow;
			boxMesh.SetUVs(0, uv);
			boxMesh.SetColors(c);
			for (int k = 0; k < Faces; k++)
			{
				boxMesh.SetTriangles(tris[k], k);
			}
			boxMesh.RecalculateBounds();
			shift = new Vector2(float.NaN, float.NaN);

			for (int k = 0; k < 5; k++)
			{
				wallMaterials[k] = plainMaterial;
			}
			wallMaterials[5] = ForTexture(WallTexture(Grid.XYToCell(x0 + w / 2, y0 - 1)));
			wallMaterials[6] = ForTexture(WallTexture(Grid.XYToCell(x0 + w / 2, y0 + h)));
			wallMaterials[7] = ForTexture(WallTexture(Grid.XYToCell(x0 - 1, y0 + h / 2)));
			wallMaterials[8] = ForTexture(WallTexture(Grid.XYToCell(x0 + w, y0 + h / 2)));

			RebuildOccupants();
			if (Bars && barsMesh.vertexCount == 0)
			{
				List<Vector3> bv = new List<Vector3>();
				List<Vector2> buv = new List<Vector2>();
				List<Color> bc = new List<Color>();
				List<int> bt = new List<int>();
				Quad(bv, buv, bc, bt, o0, new Vector2(o1.x, o0.y), o1, new Vector2(o0.x, o1.y),
					Color.white, Color.white, Color.white, Color.white, w * 2f, h);
				for (int k = 0; k < bv.Count; k++)
				{
					bv[k] = new Vector3(bv[k].x, bv[k].y, zBars);
				}
				barsMesh.SetVertices(bv);
				barsMesh.SetUVs(0, buv);
				barsMesh.SetColors(bc);
				barsMesh.SetTriangles(bt, 0);
				barsMesh.RecalculateBounds();
			}
		}

		private void LateUpdate()
		{
			if (!DrawSelf)
			{
				PlaceIfDue();
				return;
			}
			if (Shader == null || boxMesh == null || boxMesh.vertexCount == 0)
			{
				return;
			}
			ApplyParallax();
			for (int k = 0; k < Faces; k++)
			{
				Graphics.DrawMesh(boxMesh, Matrix4x4.identity, wallMaterials[k] ?? plainMaterial, 0, null, k, null, false, false);
			}
			DrawOccupants();
			if (Bars && barsMesh.vertexCount > 0)
			{
				Graphics.DrawMesh(barsMesh, Matrix4x4.identity, barsMaterial, 0, null, 0, null, false, false);
			}
			DrawnFrames++;
		}

		// Looking through a window: the camera's offset from the box's centre slides everything
		// behind the opening the other way, in proportion to depth. Only rewrites vertices when the
		// camera has moved; ~40 vertices for the box, four per occupant.
		private void ApplyParallax()
		{
			Camera cam = Camera.main;
			Vector2 want = Vector2.zero;
			if (cam != null && Parallax > 0f)
			{
				Vector3 cp = cam.transform.position;
				float cx = area.x + area.width * 0.5f, cy = area.y + area.height * 0.5f;
				float maxX = area.width * Inset * 0.8f, maxY = area.height * Inset * 0.8f;
				want = new Vector2(Mathf.Clamp(-(cp.x - cx) * Parallax, -maxX, maxX),
					Mathf.Clamp(-(cp.y - cy) * Parallax, -maxY, maxY));
			}
			if (Mathf.Abs(want.x - shift.x) < 0.002f && Mathf.Abs(want.y - shift.y) < 0.002f)
			{
				return;
			}
			shift = want;
			Shift(boxMesh, boxBase, boxNow, boxDepth);
			foreach (KeyValuePair<Mesh, KeyValuePair<Vector3[], float[]>> kv in occupantBase)
			{
				Shift(kv.Key, kv.Value.Key, null, kv.Value.Value);
			}
		}

		private void Shift(Mesh mesh, Vector3[] from, Vector3[] into, float[] depth)
		{
			if (into == null || into.Length != from.Length)
			{
				into = new Vector3[from.Length];
			}
			for (int k = 0; k < from.Length; k++)
			{
				into[k] = new Vector3(from[k].x + shift.x * depth[k], from[k].y + shift.y * depth[k], from[k].z);
			}
			mesh.vertices = into;
			mesh.RecalculateBounds();
		}

		private void DrawOccupants()
		{
			if (occupants.Count == 0)
			{
				DrawnOccupants = 0;
				return;
			}
			PlaceIfDue();
			foreach (KeyValuePair<Texture, Mesh> kv in occupantDraws)
			{
				Graphics.DrawMesh(kv.Value, Matrix4x4.identity, ForTexture(kv.Key), 0, null, 0, null, false, false);
			}
		}

		private void PlaceIfDue()
		{
			if (occupants.Count == 0)
			{
				spots.Clear();
				return;
			}
			if (Time.time >= nextPlace || spots.Count != occupants.Count)
			{
				Place();
				nextPlace = Time.time + ReplaceSeconds;
				RebuildOccupants();
				shift = new Vector2(float.NaN, float.NaN);
			}
		}

		// One mesh per texture (occupants of one species share their UI sprite's atlas), rebuilt
		// only when the sprites move or the light changes, never per frame.
		private void RebuildOccupants()
		{
			foreach (Mesh m in occupantDraws.Values)
			{
				Object.Destroy(m);
			}
			occupantDraws.Clear();
			occupantBase.Clear();
			DrawnOccupants = 0;
			if (!DrawSelf || occupants.Count == 0 || spots.Count != occupants.Count)
			{
				return;
			}
			int x0 = area.x, y0 = area.y, w = area.width;
			float light = Shade(Lux(x0 + w / 2, y0)).r;
			Dictionary<Texture, List<int>> byTex = new Dictionary<Texture, List<int>>();
			for (int i = 0; i < occupants.Count; i++)
			{
				Texture tx = occupants[i].texture;
				if (!byTex.TryGetValue(tx, out List<int> list))
				{
					byTex[tx] = list = new List<int>();
				}
				list.Add(i);
			}
			foreach (KeyValuePair<Texture, List<int>> kv in byTex)
			{
				List<Vector3> v = new List<Vector3>();
				List<Vector2> uv = new List<Vector2>();
				List<Color> c = new List<Color>();
				List<int> t = new List<int>();
				List<float> dep = new List<float>();
				// Back to front, so nearer sprites cover further ones.
				kv.Value.Sort((a, b) => spots[b].z.CompareTo(spots[a].z));
				foreach (int i in kv.Value)
				{
					Sprite s = occupants[i];
					float d = spots[i].z;
					float size = Mathf.Lerp(0.95f, 0.95f * (1f - 2f * Inset), d);
					Rect r = s.textureRect;
					float aspect = r.height > 0 ? r.width / r.height : 1f;
					float sw = size * Mathf.Min(aspect, 1.6f), sh = sw / Mathf.Max(aspect, 0.01f);
					float cx = spots[i].x, fy = spots[i].y;
					float shade = Mathf.Lerp(light, light * 0.3f, d);
					Color col = new Color(shade, shade, shade, 1f);
					int b0 = v.Count;
					v.Add(new Vector3(cx - sw / 2, fy, zOccupants));
					v.Add(new Vector3(cx + sw / 2, fy, zOccupants));
					v.Add(new Vector3(cx + sw / 2, fy + sh, zOccupants));
					v.Add(new Vector3(cx - sw / 2, fy + sh, zOccupants));
					float tw = s.texture.width, th = s.texture.height;
					float u0 = r.xMin / tw, u1 = r.xMax / tw;
					if (FacesLeft(Placements, i))
					{
						float swap = u0; u0 = u1; u1 = swap;
					}
					uv.Add(new Vector2(u0, r.yMin / th));
					uv.Add(new Vector2(u1, r.yMin / th));
					uv.Add(new Vector2(u1, r.yMax / th));
					uv.Add(new Vector2(u0, r.yMax / th));
					for (int k = 0; k < 4; k++)
					{
						c.Add(col);
						dep.Add(d);
					}
					t.Add(b0); t.Add(b0 + 2); t.Add(b0 + 1);
					t.Add(b0); t.Add(b0 + 3); t.Add(b0 + 2);
					DrawnOccupants++;
				}
				Mesh m = new Mesh { name = "DepthBoxOccupants" };
				m.SetVertices(v);
				m.SetUVs(0, uv);
				m.SetColors(c);
				m.SetTriangles(t, 0);
				m.RecalculateBounds();
				occupantDraws[kv.Key] = m;
				occupantBase[m] = new KeyValuePair<Vector3[], float[]>(v.ToArray(), dep.ToArray());
			}
		}

		// Whether occupant i is drawn mirrored in placement n: about half are, re-rolled with every
		// placement, and the same answer for every rebuild within one (so a light change does not
		// turn them round). A hash rather than Random so the draw never consumes the game's stream.
		internal static bool FacesLeft(int placement, int occupant)
		{
			uint h = (uint)placement * 2654435761u ^ (uint)(occupant + 1) * 2246822519u;
			h ^= h >> 15;
			h *= 3266489917u;
			h ^= h >> 13;
			return (h & 1u) != 0;
		}

		// Each spot: x and floor y in world units, z = depth 0 (opening) .. 1 (back face).
		private void Place()
		{
			Placements++;
			spots.Clear();
			int x0 = area.x, y0 = area.y, w = area.width, h = area.height;
			for (int i = 0; i < occupants.Count; i++)
			{
				float d = Random.Range(0.1f, 0.85f);
				float inset = Inset * d;
				float left = x0 + w * inset + 0.4f, right = x0 + w * (1f - inset) - 0.4f;
				float floorY = y0 + h * inset;
				spots.Add(new Vector3(Random.Range(left, Mathf.Max(left, right)), floorY, d));
			}
		}

		/// <summary>
		/// True when <paramref name="cell"/> can carry a face of a box beside it (library 1.3): a solid
		/// tile, or a backwall building (drywall, tempshift plate, any facade). The look draws each face
		/// from the cell bordering the opening on that side, so a box whose border cells all pass needs
		/// no backwall of its own.
		/// </summary>
		public static bool IsBorderCell(int cell)
		{
			return Grid.IsValidCell(cell) && (Grid.Solid[cell] || Grid.Objects[cell, (int)ObjectLayer.Backwall] != null);
		}

		/// <summary>
		/// The first cell bordering the area (x0, y0, w, h) on the left, right and top that fails
		/// <see cref="IsBorderCell"/>, or -1 when all pass (library 1.3). With <paramref name="below"/>
		/// the row under it is checked too. Corners are not checked: no face is drawn from them.
		/// </summary>
		public static int FirstOpenBorderCell(int x0, int y0, int w, int h, bool below)
		{
			for (int y = y0; y < y0 + h; y++)
			{
				foreach (int x in new[] { x0 - 1, x0 + w })
				{
					int c = Grid.XYToCell(x, y);
					if (!IsBorderCell(c))
					{
						return c;
					}
				}
			}
			for (int x = x0; x < x0 + w; x++)
			{
				int top = Grid.XYToCell(x, y0 + h);
				if (!IsBorderCell(top))
				{
					return top;
				}
				int under = Grid.XYToCell(x, y0 - 1);
				if (below && !IsBorderCell(under))
				{
					return under;
				}
			}
			return -1;
		}

		private float Lux(int x, int y)
		{
			int cell = Grid.XYToCell(x, y);
			return Grid.IsValidCell(cell) ? Grid.LightIntensity[cell] : 0f;
		}

		private Color Shade(float lux)
		{
			float k = Mathf.Clamp01(Ambient + (1f - Ambient) * lux / FullLux);
			return new Color(k, k, k, 1f);
		}

		private Texture WallTexture(int cell)
		{
			Element e = null;
			if (Grid.IsValidCell(cell) && Grid.Solid[cell])
			{
				e = Grid.Element[cell];
			}
			if (e == null)
			{
				PrimaryElement own = GetComponent<PrimaryElement>();
				e = own != null ? own.Element : null;
			}
			Material m = e != null && e.substance != null ? e.substance.material : null;
			if (m == null)
			{
				return null;
			}
			return m.HasProperty("_MainTex") ? m.GetTexture("_MainTex") : m.mainTexture;
		}

		private static void Quad(List<Vector3> v, List<Vector2> uv, List<Color> c, List<int> t,
			Vector2 a, Vector2 b, Vector2 d, Vector2 e, Color ca, Color cb, Color cd, Color ce, float uSpan, float vSpan)
		{
			int n = v.Count;
			v.Add(a); v.Add(b); v.Add(d); v.Add(e);
			uv.Add(new Vector2(0f, 0f));
			uv.Add(new Vector2(uSpan * 0.5f, 0f));
			uv.Add(new Vector2(uSpan * 0.5f, vSpan * 0.5f));
			uv.Add(new Vector2(0f, vSpan * 0.5f));
			c.Add(ca); c.Add(cb); c.Add(cd); c.Add(ce);
			t.Add(n); t.Add(n + 2); t.Add(n + 1);
			t.Add(n); t.Add(n + 3); t.Add(n + 2);
		}

		// One repeat of the cage front: two bars on a transparent ground, and a rail at the top.
		private static Texture2D MakeBarsTexture()
		{
			const int S = 64;
			Texture2D tex = new Texture2D(S, S, TextureFormat.RGBA32, false) { name = "DepthBoxBars", filterMode = FilterMode.Bilinear };
			Color clear = new Color(0f, 0f, 0f, 0f), dark = new Color(0.16f, 0.17f, 0.19f, 1f);
			Color steel = new Color(0.47f, 0.50f, 0.54f, 1f), hi = new Color(0.74f, 0.77f, 0.80f, 1f);
			for (int y = 0; y < S; y++)
			{
				for (int x = 0; x < S; x++)
				{
					Color col = clear;
					int bx = x % 32;
					if (bx >= 13 && bx <= 19)
					{
						col = bx == 13 || bx == 19 ? dark : (bx == 15 ? hi : steel);
					}
					if (y >= 56 && y <= 61)
					{
						col = y == 56 || y == 61 ? dark : (y == 59 ? hi : steel);
					}
					tex.SetPixel(x, y, col);
				}
			}
			tex.Apply();
			return tex;
		}
	}
}
