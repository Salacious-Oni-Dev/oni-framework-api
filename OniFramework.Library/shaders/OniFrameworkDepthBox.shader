// A ROOM BEHIND THE WALL -- the look of OniFramework.DepthBox. One quad over a backwall building's cells
// draws a box D cells deep in true one-point perspective; the same shader then draws the box's
// occupants as sprites standing on its floor, and last a cage front over the opening.
//
// THE BOX (_Mode 0). The viewer sits on the camera's axis, so a point at depth z draws at
// V + (P - V) * s(z), s(z) = E / (E + z), and the back face is the opening scaled by _BackScale.
// Per pixel the ray through the opening is tested against the four side planes; the nearest hit
// (largest s) is the face, the back plane when every side is further. Each face is the touching
// tile's own material texture (_FloorTex.. set per building), with world UVs that carry on from
// that tile into the depth, divided by its _WorldUVScale exactly as Klei/Substance does. When the
// face's edge of the opening has a backwall building on it (owner ruling D8: drywall, tempshift
// plate, a wallpaper facade), _FaceTile marks the face and it shows that building's own sprite
// instead: the frame's atlas rectangle (_FloorRect..: u0, v0 at the sprite's bottom-left, du, dv)
// repeated once per cell into the depth, times the building's tint (_FloorTint..), then recoloured
// by the world zone exactly as Klei/BatchedAnimation recolours every kanim: the zone colour's hue
// and saturation with the sprite's own lightness, mixed in by _AnimParameters.y
// (Settings.WorldZoneAnimBlend). That is where in-game drywall gets its biome cast; the atlas
// itself is neutral grey. _WorldZoneTex, _WorldSizeInfo and _AnimParameters are Klei's globals
// (SubworldZoneRenderData, Lighting) and so are deliberately not in Properties.
//
// PARALLAX. The vanishing point V comes from where the box sits on screen, read from clip space:
// at the screen centre V is the box centre, and as the box moves toward a screen edge the back
// face slides by up to _Shift cells toward the screen centre, i.e. WITH the camera, as through a
// real window (camera right of the box: back face right, more of the left wall). Screen-relative,
// so the slide in cells is the same at every zoom. Nothing on the CPU moves per frame.
//
// LIGHT. The room lights itself: exp(-z / _Lambda) from the opening, a pool on the floor just
// inside, _BackLevel on the back face; with no world light it looks as mockup A (_UnlitLevel 1),
// because ONI draws unlit tiles at full brightness and a darker room would read as a hole. The
// world's own light (_LightBufferTex, the screen-space buffer Klei's kanim shader reads) at the
// opening only adds: up to _LitBoost brighter, and the falloff reaches _LitReach times further in,
// so a lamp in front visibly sends light INTO the room.
//
// OCCUPANTS (_Mode 1). Each vertex is a sprite corner: POSITION = the feet in world units (x on
// the opening plane, y the box floor), TEXCOORD1 = the corner's offset at full size, TEXCOORD2.x =
// depth in cells. The vertex shader projects feet and size through the same V, so sprites stand on
// the drawn floor and shrink with it, and the fragment lights them like the floor they stand on.
//
// BARS (_Mode 2). Procedural round steel bars over the opening, lit by the world light.
//
// TARGETS: as OniFramework/Haze: colour; (0,0,0,alpha) to the emissive mask; zero overlay.
Shader "OniFramework/DepthBox"
{
	Properties
	{
		_MainTex ("Occupant sprite", 2D) = "white" {}
		_FloorTex ("Floor face", 2D) = "grey" {}
		_CeilTex ("Ceiling face", 2D) = "grey" {}
		_LeftTex ("Left face", 2D) = "grey" {}
		_RightTex ("Right face", 2D) = "grey" {}
		_FaceUVScale ("World UV scale: floor, ceiling, left, right", Vector) = (10, 10, 10, 10)
		_FaceTile ("1 = face shows a backwall sprite: floor, ceiling, left, right", Vector) = (0, 0, 0, 0)
		_FloorRect ("Floor sprite rect u0 v0 du dv", Vector) = (0, 0, 1, 1)
		_CeilRect ("Ceiling sprite rect", Vector) = (0, 0, 1, 1)
		_LeftRect ("Left sprite rect", Vector) = (0, 0, 1, 1)
		_RightRect ("Right sprite rect", Vector) = (0, 0, 1, 1)
		_FloorTint ("Floor sprite tint", Color) = (1, 1, 1, 1)
		_CeilTint ("Ceiling sprite tint", Color) = (1, 1, 1, 1)
		_LeftTint ("Left sprite tint", Color) = (1, 1, 1, 1)
		_RightTint ("Right sprite tint", Color) = (1, 1, 1, 1)
		_Box ("Opening x0, y0, x1, y1 (world)", Vector) = (0, 0, 3, 3)
		_Depth ("Depth, cells", Float) = 3
		_BackScale ("Back face / opening", Range(0.05, 0.95)) = 0.4
		_Shift ("Parallax: back-face slide at the screen edge, cells", Float) = 0.75
		_Lambda ("Light falloff, cells", Float) = 0.95
		_Ambient ("Ambient inside", Range(0, 1)) = 0
		_Pool ("Floor light pool", Range(0, 1)) = 0.35
		_BackLevel ("Back face light", Range(0, 1)) = 0
		_UnlitLevel ("Brightness with no world light", Range(0, 2)) = 1
		_LitBoost ("Extra brightness in full world light", Range(0, 2)) = 0.4
		_LitReach ("Extra falloff reach in full world light", Range(0, 4)) = 1
		_Mode ("0 box, 1 occupant, 2 bars", Float) = 0
		_Bars ("Vertical bars", Float) = 6
	}
	SubShader
	{
		Tags { "IGNOREPROJECTOR" = "true" "PreviewType" = "Plane" "QUEUE" = "Transparent" "RenderType" = "Transparent" }
		Pass
		{
			ZWrite Off
			Cull Off
			Blend SrcAlpha OneMinusSrcAlpha
			HLSLPROGRAM
			#pragma vertex vert
			#pragma fragment frag
			#pragma target 3.0
			#include "UnityCG.cginc"

			sampler2D _MainTex;
			sampler2D _FloorTex;
			sampler2D _CeilTex;
			sampler2D _LeftTex;
			sampler2D _RightTex;
			sampler2D _LightBufferTex;
			sampler2D _WorldZoneTex;
			float4 _WorldSizeInfo;
			float4 _AnimParameters;
			float4 _FaceUVScale;
			float4 _FaceTile;
			float4 _FloorRect, _CeilRect, _LeftRect, _RightRect;
			float4 _FloorTint, _CeilTint, _LeftTint, _RightTint;
			float4 _Box;
			float _Depth;
			float _BackScale;
			float _Shift;
			float _Lambda;
			float _Ambient;
			float _Pool;
			float _BackLevel;
			float _UnlitLevel;
			float _LitBoost;
			float _LitReach;
			float _Mode;
			float _Bars;

			struct appdata
			{
				float4 vertex : POSITION;
				float2 uv : TEXCOORD0;
				float2 corner : TEXCOORD1;
				float2 depth : TEXCOORD2;
			};

			struct v2f
			{
				float4 pos : SV_POSITION;
				float2 uv : TEXCOORD0;
				float2 world : TEXCOORD1;
				float2 vanish : TEXCOORD2;   // V, world units
				float2 lightUV : TEXCOORD3;  // the opening's centre in the light buffer
				float depth : TEXCOORD4;     // occupants: depth in cells
			};

			struct FragOut
			{
				float4 target0 : SV_Target0;
				float4 target1 : SV_Target1;
				float4 target2 : SV_Target2;
			};

			float EyeDistance()
			{
				return _Depth * _BackScale / (1.0 - _BackScale);
			}

			float2 VanishingPoint(float z)
			{
				float2 c = (_Box.xy + _Box.zw) * 0.5;
				float4 clip = mul(UNITY_MATRIX_VP, float4(c, z, 1.0));
				float2 u = clamp(clip.xy / clip.w, -1.0, 1.0);
				// Clip y is flipped on some APIs; the vertical slide follows the screen either way.
				#if UNITY_UV_STARTS_AT_TOP
				if (_ProjectionParams.x < 0.0) u.y = -u.y;
				#endif
				float2 slide = -u * _Shift;
				return c + slide / (1.0 - _BackScale);
			}

			v2f vert(appdata v)
			{
				v2f o;
				float4 wp = mul(unity_ObjectToWorld, v.vertex);
				float2 vanish = VanishingPoint(wp.z);
				o.depth = v.depth.x;
				if (_Mode > 0.5 && _Mode < 1.5)
				{
					float E = EyeDistance();
					float k = E / (E + v.depth.x);
					float2 feet = vanish + (wp.xy - vanish) * k;
					wp.xy = feet + v.corner * k;
				}
				o.pos = mul(UNITY_MATRIX_VP, wp);
				o.uv = v.uv;
				o.world = wp.xy;
				o.vanish = vanish;
				float2 c = (_Box.xy + _Box.zw) * 0.5;
				float4 lc = mul(UNITY_MATRIX_VP, float4(c, wp.z, 1.0));
				// Exactly as Klei/BatchedAnimation reads it: clip xy * 0.5 + 0.5, no flip, so the
				// lookup lands where the light buffer was drawn on every camera that renders it.
				o.lightUV = lc.xy / lc.w * 0.5 + 0.5;
				return o;
			}

			// 0 (no world light at the opening) .. 1 (full).
			float WorldLight(float2 luv)
			{
				float3 l = tex2Dlod(_LightBufferTex, float4(luv, 0, 0)).rgb;
				return saturate(dot(l, float3(0.3, 0.59, 0.11)));
			}

			float RoomLight(float z, bool floorFace, float world)
			{
				float reach = 1.0 + _LitReach * world;
				float l = _Ambient + (1.0 - _Ambient) * exp(-z / (_Lambda * reach));
				if (floorFace) l += _Pool * exp(-z / (0.6 * reach));
				return l * (_UnlitLevel + _LitBoost * world);
			}

			float4 Face(sampler2D tex, float2 uv, float scale, float2 dx, float2 dy)
			{
				return tex2Dgrad(tex, uv / scale, dx / scale, dy / scale);
			}

			float3 HueToRgb(float h)
			{
				return saturate(float3(abs(h * 6.0 - 3.0) - 1.0, 2.0 - abs(h * 6.0 - 2.0), 2.0 - abs(h * 6.0 - 4.0)));
			}

			// Klei/BatchedAnimation's zone recolour: hue and saturation of the zone colour at world
			// point p, lightness of col, mixed in by _AnimParameters.y. A grey zone gives grey.
			float3 ZoneTint(float3 col, float2 p)
			{
				float3 z = tex2Dlod(_WorldZoneTex, float4(p * _WorldSizeInfo.zw, 0, 0)).rgb;
				float zmin = min(z.r, min(z.g, z.b)), zmax = max(z.r, max(z.g, z.b));
				float chroma = zmax - zmin;
				float h = 0.0, sat = 0.0;
				if (chroma > 0.0)
				{
					sat = zmin + zmax < 1.0 ? chroma / (zmin + zmax) : chroma / (2.0 - zmin - zmax);
					float3 d = ((zmax - z.rgb) / 6.0 + chroma * 0.5) / chroma;
					h = zmax == z.r ? d.z - d.y : zmax == z.g ? 1.0 / 3.0 + d.x - d.z : 2.0 / 3.0 + d.y - d.x;
					h = frac(h);
				}
				float l = (min(col.r, min(col.g, col.b)) + max(col.r, max(col.g, col.b))) * 0.5;
				float c2 = (1.0 - abs(2.0 * l - 1.0)) * sat;
				float3 hsl = (HueToRgb(h) - 0.5) * c2 + l;
				return lerp(col, hsl, _AnimParameters.y);
			}

			// A face: the backwall sprite tiled once per cell when tile > 0.5, else the material.
			// A sprite's see-through pixels show as the dark of the room, not the world behind.
			// p is the pixel on the opening plane, i.e. the backwall cell drawn behind it.
			float3 FaceOf(sampler2D tex, float2 uv, float scale, float tile, float4 rect, float4 tint,
				float2 dx, float2 dy, float2 p)
			{
				float3 col = Face(tex, uv, scale, dx, dy).rgb;
				if (tile > 0.5)
				{
					float4 c = tex2Dgrad(tex, rect.xy + frac(uv) * rect.zw, dx * rect.zw, dy * rect.zw);
					col = ZoneTint(c.rgb * tint.rgb, p) * c.a;
				}
				return col;
			}

			FragOut Out(float3 col, float alpha)
			{
				FragOut o;
				o.target0 = float4(col, alpha);
				o.target1 = float4(0.0, 0.0, 0.0, alpha);
				o.target2 = float4(0.0, 0.0, 0.0, 0.0);
				return o;
			}

			float3 Box(v2f i, float world)
			{
				float x0 = _Box.x, y0 = _Box.y, x1 = _Box.z, y1 = _Box.w;
				float2 V = i.vanish;
				float2 d = i.world - V;
				float sx = d.x < 0.0 ? d.x / min(x0 - V.x, -1e-4) : d.x / max(x1 - V.x, 1e-4);
				float sy = d.y < 0.0 ? d.y / min(y0 - V.y, -1e-4) : d.y / max(y1 - V.y, 1e-4);
				float s = max(max(sx, sy), _BackScale);
				float E = EyeDistance();
				float z = E * (1.0 / s - 1.0);
				float2 w = V + d / s;
				// Texture gradients from the screen-space change of the hit point, so the mips
				// follow the perspective and do not seam where two faces meet.
				float2 gx = ddx(i.world) / s, gy = ddy(i.world) / s;
				float3 col;
				float light;
				if (s <= _BackScale + 1e-5)
				{
					col = FaceOf(_FloorTex, w, _FaceUVScale.x, _FaceTile.x, _FloorRect, _FloorTint, gx, gy, i.world);
					light = (_BackLevel + _Ambient) * (_UnlitLevel + _LitBoost * world);
				}
				else if (sx >= sy)
				{
					bool left = d.x < 0.0;
					float2 uv = float2(left ? x0 - z : x1 + z, w.y);
					col = left ? FaceOf(_LeftTex, uv, _FaceUVScale.z, _FaceTile.z, _LeftRect, _LeftTint, gx, gy, i.world)
						: FaceOf(_RightTex, uv, _FaceUVScale.w, _FaceTile.w, _RightRect, _RightTint, gx, gy, i.world);
					light = 0.78 * RoomLight(z, false, world);
				}
				else if (d.y < 0.0)
				{
					col = FaceOf(_FloorTex, float2(w.x, y0 - z), _FaceUVScale.x, _FaceTile.x, _FloorRect, _FloorTint, gx, gy, i.world);
					light = RoomLight(z, true, world);
				}
				else
				{
					col = FaceOf(_CeilTex, float2(w.x, y1 + z), _FaceUVScale.y, _FaceTile.y, _CeilRect, _CeilTint, gx, gy, i.world);
					light = 0.62 * RoomLight(z, false, world);
				}
				return col * light;
			}

			// One round bar across f (0..1): steel with a highlight off-centre.
			float3 Steel(float f)
			{
				float g = 0.27 + 0.59 * pow(sin(3.14159 * min(1.0, f * 1.4)), 2.0);
				return float3(g, g + 0.016, g + 0.04);
			}

			float4 Bars(float2 p)
			{
				float x0 = _Box.x, y0 = _Box.y, x1 = _Box.z, y1 = _Box.w;
				float aa = max(fwidth(p.x), 1e-4);
				float best = 0.0;
				float3 col = 0;
				// frame
				float fr = 0.11;
				float4 dist = float4(p.x - x0, x1 - p.x, p.y - y0, y1 - p.y);
				float edge = min(min(dist.x, dist.y), min(dist.z, dist.w));
				float a = saturate((fr - edge) / aa + 0.5);
				if (a > best) { best = a; col = Steel(saturate(edge / fr)); }
				// verticals
				float n = max(_Bars, 1.0) + 1.0;
				float pitch = (x1 - x0) / n;
				float k = round((p.x - x0) / pitch);
				if (k >= 1.0 && k <= n - 1.0)
				{
					float off = p.x - (x0 + k * pitch);
					float t = 0.035;
					a = saturate((t - abs(off)) / aa + 0.5);
					if (a > best) { best = a; col = Steel(saturate((off + t) / (2.0 * t))); }
				}
				// rail
				float ry = y0 + 0.62 * (y1 - y0);
				float roff = p.y - ry;
				a = saturate((0.045 - abs(roff)) / aa + 0.5);
				if (a > best) { best = a; col = Steel(saturate((0.045 - roff) / 0.09)); }
				return float4(col, best);
			}

			FragOut frag(v2f i)
			{
				float world = WorldLight(i.lightUV);
				if (_Mode < 0.5)
				{
					return Out(Box(i, world), 1.0);
				}
				if (_Mode < 1.5)
				{
					if (any(i.world < _Box.xy) || any(i.world > _Box.zw)) discard;
					float4 c = tex2D(_MainTex, i.uv);
					float l = min(1.0 + _LitBoost, RoomLight(i.depth, true, world));
					return Out(c.rgb * l, c.a);
				}
				float4 b = Bars(i.world);
				if (b.a <= 0.0) discard;
				return Out(b.rgb * (_UnlitLevel + _LitBoost * world), b.a);
			}
			ENDHLSL
		}
	}
}
