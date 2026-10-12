// SPARKS, EMBERS AND SMOKE PUFFS (the idea for the smoke system came from Discord user Kaz). The
// material of OniFramework.FireVisuals' one shared ParticleSystem, Stationeers' AtmosphericFire shape.
//
// A soft round dot from the particle's UVs, no texture. The particle colour carries everything:
// rgb is a spark's hot colour or a puff's dark grey, a its fade. The emissive mask (SV_Target1.x,
// what Klei/PostFX/BloomMask multiplies the scene by) is the particle's BRIGHTNESS times its alpha,
// so sparks bloom and smoke does not -- Klei/BloomedParticleShader writes a flat 1 there, which
// would make a smoke puff glow.
Shader "OniFramework/Spark"
{
	Properties
	{
		_Softness ("Edge softness", Float) = 1.6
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

			float _Softness;

			struct appdata
			{
				float4 vertex : POSITION;
				float2 uv : TEXCOORD0;
				float4 color : COLOR;
			};

			struct v2f
			{
				float4 pos : SV_POSITION;
				float2 uv : TEXCOORD0;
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
				o.color = v.color;
				return o;
			}

			FragOut frag(v2f i)
			{
				float r = length(i.uv - 0.5) * 2.0;
				float disc = pow(saturate(1.0 - r), _Softness);
				float alpha = disc * i.color.a;
				float bright = max(i.color.r, max(i.color.g, i.color.b));
				FragOut o;
				o.target0 = float4(i.color.rgb, alpha);
				o.target1 = float4(saturate(bright * bright * alpha), 0.0, 0.0, alpha);
				o.target2 = float4(0.0, 0.0, 0.0, 0.0);
				return o;
			}
			ENDHLSL
		}
	}
}
