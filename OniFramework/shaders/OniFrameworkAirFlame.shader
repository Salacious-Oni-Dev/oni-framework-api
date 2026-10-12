// GAS BURNING IN THE AIR (the idea for the smoke system came from Discord user Kaz). Drawn by OniFramework.FireVisuals for a fire whose fuel
// is a GAS (FireState.InAir): one quad per burning cell, CENTRED on the cell and larger than it, all
// such fires in one mesh, one draw call.
//
// WHY NOT OniFramework/Flame: that shader is a teardrop anchored to the floor of its cell, a
// campfire's shape. Burning gas has no floor to stand on; it fills its cell and licks outward in
// every direction, rising a little. Drawn with the floor flame, it reads as a fire spreading up
// from below.
//
// WHAT THE VERTEX DATA CARRIES, per fire -- the same layout as OniFramework/Flame so FireVisuals
// fills both meshes the same way:
//   uv        0..1 across the quad;
//   color     rgb = FireLook.FlameColor, a = how present the fire is;
//   texcoord1 x = per-fire seed, y = clean burn 0..1.
//
// THE SHAPE is a soft ball (so neighbouring burning cells overlap into one sheet of flame), its
// edge torn by domain-warped noise that churns and drifts upward, so a burning pocket reads as a
// rolling body of flame rather than a grid of candles. The centre runs toward white on a clean burn;
// a sooty burn is darker and redder at its edges.
//
// TARGETS as OniFramework/Flame: colour, ONI's emissive mask for bloom, zero overlay.
Shader "OniFramework/AirFlame"
{
	Properties
	{
		_Churn ("Churn speed", Float) = 0.9
		_Rise ("Upward drift", Float) = 0.55
		_Tear ("Edge tearing by noise", Float) = 0.85
		_Core ("White core on a clean burn", Float) = 0.5
		_Glow ("Bloom strength", Float) = 0.9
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
			#include "UnityCG.cginc"

			float _Churn;
			float _Rise;
			float _Tear;
			float _Core;
			float _Glow;

			struct appdata
			{
				float4 vertex : POSITION;
				float2 uv : TEXCOORD0;
				float2 data : TEXCOORD1;
				float4 color : COLOR;
			};

			struct v2f
			{
				float4 pos : SV_POSITION;
				float2 uv : TEXCOORD0;
				float2 data : TEXCOORD1;
				float4 color : COLOR;
				float2 world : TEXCOORD2;
			};

			struct FragOut
			{
				float4 target0 : SV_Target0;
				float4 target1 : SV_Target1;
				float4 target2 : SV_Target2;
			};

			v2f vert(appdata v)
			{
				v2f o;
				o.pos = UnityObjectToClipPos(v.vertex);
				o.uv = v.uv;
				o.data = v.data;
				o.color = v.color;
				o.world = mul(unity_ObjectToWorld, v.vertex).xy;
				return o;
			}

			float hash21(float2 p)
			{
				p = frac(p * float2(123.34, 456.21));
				p += dot(p, p + 45.32);
				return frac(p.x * p.y);
			}

			float vnoise(float2 p)
			{
				float2 i = floor(p);
				float2 f = frac(p);
				float2 u = f * f * (3.0 - 2.0 * f);
				float a = hash21(i);
				float b = hash21(i + float2(1, 0));
				float c = hash21(i + float2(0, 1));
				float d = hash21(i + float2(1, 1));
				return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
			}

			float fbm3(float2 p)
			{
				return vnoise(p) * 0.55 + vnoise(p * 2.07 + 11.3) * 0.3 + vnoise(p * 4.31 + 27.1) * 0.15;
			}

			FragOut frag(v2f i)
			{
				float clean = saturate(i.data.y);
				float t = _Time.y;
				// Noise in WORLD space, so two neighbouring burning cells share one continuous
				// churning field and merge into a sheet instead of tiling.
				float2 w = i.world * 1.3;
				float2 warp = float2(fbm3(w + float2(0.0, -t * _Rise) + t * _Churn * 0.3),
					fbm3(w * 1.1 + float2(7.7, -t * _Rise * 1.2)));
				float n = fbm3(w * 1.6 + (warp - 0.5) * 1.8 + float2(0.0, -t * _Rise * 1.6));

				// A soft ball, nudged up a little: hot gas rises.
				float2 d = i.uv - float2(0.5, 0.45);
				float r = length(d) * 2.0;
				float ball = saturate(1.0 - r);
				float shape = saturate(ball * 1.7 - (1.0 - n) * _Tear * (0.35 + r));
				float alpha = saturate(shape * 1.6) * i.color.a;

				float core = saturate(shape * 2.0 - 0.9);
				float3 col = lerp(i.color.rgb, float3(1.0, 0.96, 0.85), core * _Core * clean);
				float edgeSoot = (1.0 - clean) * saturate(r * 1.4);
				col *= lerp(1.0, 0.35, edgeSoot);

				float glow = alpha * _Glow * lerp(0.35, 1.0, clean) * (1.0 - edgeSoot * 0.7);

				FragOut o;
				o.target0 = float4(col, alpha);
				o.target1 = float4(saturate(glow), 0.0, 0.0, alpha);
				o.target2 = float4(0.0, 0.0, 0.0, 0.0);
				return o;
			}
			ENDHLSL
		}
	}
}
