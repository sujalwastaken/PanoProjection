Shader "Hidden/PanoramaTransform"
{
    Properties
    {
        _TransformTex ("Texture to Transform", 2D) = "transparent" {}
        _Opacity ("Opacity", Range(0,1)) = 1.0
        _TransformScale ("Scale", Float) = 1.0 // NEW: Scale Property
    }
    SubShader
    {
        Tags { "RenderType"="Transparent" "Queue"="Transparent" }
        Blend SrcAlpha OneMinusSrcAlpha
        Cull Off ZWrite Off ZTest Always

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            struct appdata { float4 vertex : POSITION; float2 uv : TEXCOORD0; };
            struct v2f { float2 uv : TEXCOORD0; float4 vertex : SV_POSITION; };

            sampler2D _TransformTex;
            float4x4 _InverseRotation;
            float _Opacity;
            float _TransformScale; // NEW

            #define PI 3.14159265359

            v2f vert (appdata v) { v2f o; o.vertex = UnityObjectToClipPos(v.vertex); o.uv = v.uv; return o; }

            float3 UVToDir(float2 uv) {
                float lon = (uv.x - 0.5) * 2.0 * PI;
                float lat = (0.5 - uv.y) * PI;
                float cosLat = cos(lat);
                return float3(cosLat * sin(lon), sin(lat), cosLat * cos(lon));
            }

            fixed4 frag (v2f i) : SV_Target {
                float3 sphereDir = UVToDir(i.uv);
                
                // 1. Rotate vector
                float3 localDir = mul((float3x3)_InverseRotation, sphereDir);

                // 2. SCALE SPHERICAL PROJECTION (Bend rays towards/away from center)
                localDir.xy /= _TransformScale;
                localDir = normalize(localDir);

                // 3. Convert back to UV
                float lon = atan2(localDir.x, localDir.z);
                float lat = asin(clamp(localDir.y, -1.0, 1.0));
                
                float2 targetUV;
                targetUV.x = frac(lon / (2.0 * PI) + 0.5);
                targetUV.y = saturate(0.5 - lat / PI);

                fixed4 col = tex2D(_TransformTex, targetUV);
                col.a *= _Opacity;
                return col;
            }
            ENDCG
        }
    }
}