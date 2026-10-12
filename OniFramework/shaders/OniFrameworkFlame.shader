// THE FLAME BODY (the idea for the smoke system came from Discord user Kaz). Drawn by OniFramework.FireVisuals: one quad
// per visible fire, all fires in one mesh, one draw call.
//
// WHAT THE VERTEX DATA CARRIES, per fire (the same on its four corners):
//   uv        0..1 across the quad, y up from the flame's base;
//   color     rgb = FireLook.FlameColor (temperature hue, already pulled toward soot by clean
//             burn), a = how present the fire is (fades a dying fire out);
//   texcoord1 x = a per-fire seed so neighbouring flames do not move in step,
//             y = clean burn 0..1 (darkens and reddens the tip, and lowers the glow).
//
// THE SHAPE is a teardrop eroded by two octaves of value noise scrolling upward, so the flame
// licks and splits at the top and stays whole at the base; the core runs toward white on a clean
// burn and a sooty fire's tip goes dark.
//
// THE THREE TARGETS follow every ONI world shader: SV_Target0 is the
// colour, SV_Target1.x is the emissive mask Klei/PostFX/BloomMask multiplies the scene by -- the
// same (glow, 0, 0, alpha) Klei/BloomedParticleShader writes -- so ONI's own bloom makes the flame
// glow, and SV_Target2 (the coloured-overlay buffer) gets zero. Blended per target, so the
// emissive mask keeps whatever was behind a transparent edge.
Shader "OniFramework/Flame"
{
	Properties
	{
		_Speed ("Rise speed", Float) = 1.6
		_Lick ("Sideways lick", Float) = 0.22
		_Erode ("Erosion by noise", Float) = 0.75
		_Core ("White core on a clean burn", Float) = 0.65
		_Glow ("Bloom strength", Float) = 1.0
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

			float _Speed;
			float _Lick;
			float _Erode;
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

			float fbm2(float2 p)
			{
				return vnoise(p) * 0.65 + vnoise(p * 2.13 + 17.7) * 0.35;
			}

			FragOut frag(v2f i)
			{
				float seed = i.data.x * 61.0;
				float clean = saturate(i.data.y);
				float y = i.uv.y;
				float t = _Time.y * _Speed;

				// Noise scrolls UP the flame, faster at the top.
				float2 q = float2(i.uv.x * 3.0 + seed, y * 2.2 - t);
				float n1 = fbm2(q);
				float n2 = fbm2(q * 1.9 + float2(5.2, -t * 0.7));

				// Sideways lick grows with height; the base stays anchored.
				float x = i.uv.x - 0.5 + (n1 - 0.5) * _Lick * (0.2 + y);

				// Teardrop: wide at the base, a point at the top.
				float halfWidth = lerp(0.42, 0.03, pow(saturate(y), 0.85));
				float body = saturate(1.0 - abs(x) / max(halfWidth, 1e-3));
				body *= saturate(y * 6.0 + 0.15);            // rounded base
				body *= saturate((1.0 - y) * 2.5);           // fades out at the top

				// Erosion: the noise eats the flame more the higher it is, splitting the tip.
				float shape = saturate(body * 1.6 - n2 * _Erode * (0.25 + y));
				float alpha = saturate(shape * 1.8) * i.color.a;

				// Colour: the fire's hue, a hot core running toward white on a clean burn, a dark
				// tip on a sooty one.
				float core = saturate(shape * 2.2 - 1.0);
				float3 col = lerp(i.color.rgb, float3(1.0, 0.97, 0.88), core * _Core * clean);
				float tipSoot = (1.0 - clean) * smoothstep(0.35, 1.0, y);
				col *= lerp(1.0, 0.3, tipSoot);

				float glow = alpha * _Glow * lerp(0.35, 1.0, clean) * (1.0 - tipSoot * 0.8);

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
