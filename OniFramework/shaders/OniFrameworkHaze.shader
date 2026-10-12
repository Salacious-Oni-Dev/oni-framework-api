// SMOKE IN THE AIR -- the haze of OniFramework.SmokeHaze (the idea for the smoke system came from
// Discord user Kaz). One quad over the visible part of the world, textured
// with the SIM'S OWN airborne particulate: every texel is one cell, its colour the cell's smoke
// makeup (soot near black, ash pale grey, dust tan, mixed by how much of each the cell carries) and
// its alpha how much of it there is. The sim moves that particulate with the gas and settles it out
// slowly, so the haze plumes where hot gas carries it and lingers where it stalls -- the shader adds
// no smoke of its own.
//
// TWO TEXTURES AND A BLEND: the sim publishes a new field five times a second; the C# side keeps the
// previous one and the new one and _Blend walks between them, so the haze drifts instead of stepping.
//
// THE BILLOW: filtered across cells the field is a soft blur. A world-space, domain-warped noise
// that rolls upward multiplies its alpha, so thin smoke breaks into wisps and thick smoke churns,
// moving up as a plume does. The noise only thins smoke; it never adds any where the sim has none.
//
// TARGETS: colour; the emissive mask gets (0, 0, 0, alpha) so smoke in front of a flame dims its
// bloom instead of glowing; zero overlay.
Shader "OniFramework/Haze"
{
	Properties
	{
		_MainTex ("Particulate field, current", 2D) = "black" {}
		_PrevTex ("Particulate field, previous", 2D) = "black" {}
		_Blend ("Previous to current", Range(0, 1)) = 1
		_Rise ("Billow rise speed", Float) = 0.12
		_Billow ("Billow depth", Range(0, 1)) = 0.55
		_Scale ("Billow size, per cell", Float) = 0.45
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

			sampler2D _MainTex;
			sampler2D _PrevTex;
			float _Blend;
			float _Rise;
			float _Billow;
			float _Scale;

			struct appdata
			{
				float4 vertex : POSITION;
				float2 uv : TEXCOORD0;
			};

			struct v2f
			{
				float4 pos : SV_POSITION;
				float2 uv : TEXCOORD0;
				float2 world : TEXCOORD1;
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
				return vnoise(p) * 0.55 + vnoise(p * 2.03 + 13.1) * 0.3 + vnoise(p * 4.17 + 31.7) * 0.15;
			}

			FragOut frag(v2f i)
			{
				float4 cur = tex2D(_MainTex, i.uv);
				float4 prev = tex2D(_PrevTex, i.uv);
				float4 f = lerp(prev, cur, saturate(_Blend));

				float t = _Time.y;
				float2 w = i.world * _Scale;
				float2 warp = float2(fbm3(w + float2(t * 0.03, -t * _Rise)),
					fbm3(w * 1.2 + float2(5.3, -t * _Rise * 1.3)));
				float n = fbm3(w * 1.7 + (warp - 0.5) * 2.2 + float2(0.0, -t * _Rise * 1.8));
				// Thick smoke is barely broken up; thin smoke becomes wisps.
				float thin = 1.0 - f.a;
				float billow = lerp(1.0, saturate(n * 1.6 - 0.15), _Billow * (0.35 + 0.65 * thin));
				float alpha = saturate(f.a * billow);

				// Darker in the churn's hollows, so even uniform smoke has depth.
				float3 col = f.rgb * lerp(0.75, 1.1, n);

				FragOut o;
				o.target0 = float4(col, alpha);
				o.target1 = float4(0.0, 0.0, 0.0, alpha);
				o.target2 = float4(0.0, 0.0, 0.0, 0.0);
				return o;
			}
			ENDHLSL
		}
	}
}
