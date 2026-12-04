Shader "RollWithUs/Nature Portal Wormhole"
{
    Properties
    {
        _DeepColor ("Depth", Color) = (0.005, 0.018, 0.065, 1)
        _AquaColor ("Swirl", Color) = (0.02, 0.65, 0.8, 1)
        _FoamColor ("Luminous edge", Color) = (0.6, 1.8, 2, 1)
        _TurnsPerSecond ("Vortex turns per second", Float) = 0.25
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Opaque" "Queue"="Geometry" }
        Cull Off
        Pass
        {
            Tags { "LightMode"="UniversalForward" }
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            CBUFFER_START(UnityPerMaterial)
                float4 _DeepColor, _AquaColor, _FoamColor;
                float _TurnsPerSecond;
            CBUFFER_END
            struct Attributes { float4 positionOS : POSITION; float2 uv : TEXCOORD0; };
            struct Varyings { float4 positionCS : SV_POSITION; float2 uv : TEXCOORD0; };
            Varyings Vert(Attributes input)
            {
                Varyings output;
                output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                output.uv = input.uv;
                return output;
            }
            half4 Frag(Varyings input) : SV_Target
            {
                float2 p = input.uv * 2.0 - 1.0;
                float r = saturate(length(p));
                float turn = frac(_Time.y * _TurnsPerSecond) * TWO_PI;
                float angle = atan2(p.y, p.x) - turn;
                float spiral = angle + r * 4.5;
                float band = pow(saturate(0.5 + 0.5 * cos(spiral * 3.0)), 3.0);
                // A brighter arm makes a full turn readable even when the three arms overlap their previous positions.
                float highlight = pow(saturate(0.5 + 0.5 * cos(spiral)), 5.0);
                float depth = smoothstep(0.04, 0.65, r);
                float3 color = lerp(_DeepColor.rgb, _AquaColor.rgb, depth * (0.14 + band * 0.76));
                color += _FoamColor.rgb * (0.24 * band * highlight * depth);
                color += _FoamColor.rgb * pow(r, 12.0) * 0.3;
                return half4(color, 1);
            }
            ENDHLSL
        }
        // Let the scene outline see the portal surface instead of the island behind it.
        UsePass "Universal Render Pipeline/Unlit/DepthOnly"
        UsePass "Universal Render Pipeline/Unlit/DepthNormalsOnly"
    }
}
