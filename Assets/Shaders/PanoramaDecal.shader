Shader "Hidden/PanoramaDecal"
{
    Properties
    {
        _MainTex ("Background", 2D) = "transparent" {}
        _DecalTex ("Decal Texture", 2D) = "white" {}
        _DecalScale ("Decal Scale (tan FOV)", Float) = 1.0
        _DecalAspect ("Decal Aspect Ratio", Float) = 1.0
        _Opacity ("Opacity", Range(0,1)) = 1.0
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

            sampler2D _MainTex;
            sampler2D _DecalTex;
            float4x4 _InverseRotation;
            float _DecalScale;
            float _DecalAspect;
            float _Opacity;

            #define PI 3.14159265359

            v2f vert (appdata v) {
                v2f o;
                o.vertex = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                return o;
            }

            float3 UVToDir(float2 uv) {
                float lon = (uv.x - 0.5) * 2.0 * PI;
                float lat = (0.5 - uv.y) * PI;
                float cosLat = cos(lat);
                return float3(cosLat * sin(lon), sin(lat), cosLat * cos(lon));
            }

            fixed4 frag (v2f i) : SV_Target {
                // 1. Convert Equirectangular UV to 3D Sphere Vector
                float3 sphereDir = UVToDir(i.uv);

                // 2. Rotate the vector inversely to the decal's transform
                float3 localDir = mul((float3x3)_InverseRotation, sphereDir);

                // 3. Project onto flat 2D plane (Z-forward)
                if (localDir.z <= 0.001) return fixed4(0,0,0,0);

                float2 projUV;
                
                // --- THE FIX ---
                // X remains POSITIVE (matches normal screen space)
                // Y becomes NEGATIVE (fixes the upside-down LoadImage and inverted camera Y)
                projUV.x = (localDir.x / (localDir.z * _DecalScale * _DecalAspect)) * 0.5 + 0.5;
                projUV.y = (-localDir.y / (localDir.z * _DecalScale)) * 0.5 + 0.5;

                // 4. Check bounds to crop the image edges
                if (projUV.x < 0 || projUV.x > 1 || projUV.y < 0 || projUV.y > 1) 
                    return fixed4(0,0,0,0);

                fixed4 decalCol = tex2D(_DecalTex, projUV);
                decalCol.a *= _Opacity;
                return decalCol;
            }
            ENDCG
        }
    }
}