Shader "Hidden/PanoramaGridComposite"
{
    Properties
    {
        _MainTex ("Base", 2D) = "white" {}
        _ColorX ("Color X", Color) = (1,0,0,1)
        _ColorY ("Color Y", Color) = (0,1,0,1)
        _ColorZ ("Color Z", Color) = (0,0,1,1)
        _GhostColor ("Ghost Color", Color) = (1,1,0,1)
        _Subdivisions ("Subdivisions", Float) = 8.0
        _Thickness ("Thickness", Float) = 1.0
        _Opacity ("Opacity", Float) = 0.5
        _Falloff ("Grid Falloff", Float) = 0.15 
        _UseGrid ("Use Grid", Float) = 0.0
        _ShowDiagonals ("Show Diagonals", Float) = 0.0
        _GridAxisMode ("Grid Axis Mode", Float) = 0.0
        _GhostNormal ("Ghost Normal", Vector) = (0,0,0,0)
        _TargetVP ("Target VP", Vector) = (0,0,0,0)
    }
    SubShader
    {
        Tags { "RenderType"="Opaque" }
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            struct appdata { float4 vertex : POSITION; float2 uv : TEXCOORD0; };
            struct v2f { float2 uv : TEXCOORD0; float4 vertex : SV_POSITION; };

            sampler2D _MainTex;
            float4 _ColorX, _ColorY, _ColorZ, _GhostColor;
            float _Subdivisions, _Thickness, _Opacity, _UseGrid, _ShowDiagonals, _GridAxisMode, _Falloff;
            float4 _GhostNormal, _TargetVP, _Rot0, _Rot1, _Rot2;

            #define PI 3.14159265359

            v2f vert (appdata v) { v2f o; o.vertex = UnityObjectToClipPos(v.vertex); o.uv = v.uv; return o; }

            float3 UVToDir(float2 uv) {
                float lon = (uv.x - 0.5) * 2.0 * PI; float lat = (0.5 - uv.y) * PI; float cosLat = cos(lat);
                return float3(cosLat * sin(lon), sin(lat), cosLat * cos(lon));
            }

            void DrawPlusVP(float3 localDir, float3 vpDir, fixed4 color, float size, float screenStretch, inout fixed4 vpLayer) {
                float angle = acos(clamp(abs(dot(localDir, normalize(vpDir))), 0.0, 1.0));
                if (angle > size) return;

                float3 up = (abs(vpDir.y) > 0.9) ? float3(1,0,0) : float3(0,1,0);
                float3 right = normalize(cross(vpDir, up));
                up = normalize(cross(right, vpDir));

                float dx = abs(dot(localDir, right));
                float dy = abs(dot(localDir, up));

                float thickness = size * 0.15 * max(0.5, _Thickness); 
                
                float fwX = (abs(ddx(dx)) * screenStretch + abs(ddy(dx))) * 1.5; 
                float fwY = (abs(ddx(dy)) * screenStretch + abs(ddy(dy))) * 1.5;
                float fwAngle = (abs(ddx(angle)) * screenStretch + abs(ddy(angle))) * 1.5;

                float lineX = 1.0 - smoothstep(thickness - fwY, thickness + fwY, dy);
                float lineY = 1.0 - smoothstep(thickness - fwX, thickness + fwX, dx);
                float alpha = max(lineX, lineY) * (1.0 - smoothstep(size - fwAngle, size, angle));
                
                vpLayer = max(vpLayer, alpha * color);
            }

            void DrawPlane(float u, float v, float n, fixed4 colU, fixed4 colV, float planeMask, float baseLineW, float screenStretch, inout fixed4 layer) {
                if (planeMask < 0.5 || abs(n) < 0.0001) return;
                
                float2 uv = float2(u, v) / abs(n) * _Subdivisions;
                float2 uvGrid = uv * 2.0; 
                float2 dist = abs(frac(uvGrid + 0.5) - 0.5);
                
                float2 fw = abs(ddx(uvGrid)) * screenStretch + abs(ddy(uvGrid));
                fw = max(fw, 0.0001); 
                
                float depth = abs(n);
                float fadeOpacity = smoothstep(_Falloff * 0.1, _Falloff + 0.001, depth); 
                float lineW = baseLineW * smoothstep(0.0, 0.4, depth); 
                
                float2 lines = 1.0 - smoothstep(fw * max(0.01, lineW - 0.5), fw * (lineW + 1.0), dist);

                float2 idx = floor(uvGrid + 0.5);
                float2 isMajor = step(fmod(abs(idx), 2.0), 0.5); 
                
                fixed4 grey = fixed4(0.5, 0.5, 0.5, 1.0);
                fixed4 cU = lerp(grey, colU, isMajor.x);
                fixed4 cV = lerp(grey, colV, isMajor.y);

                float2 isZero = step(abs(idx), 0.1);
                cU = lerp(cU, colU * 1.5, isZero.x);
                cV = lerp(cV, colV * 1.5, isZero.y);
                float2 linesM = 1.0 - smoothstep(fw * max(0.01, lineW*2.0 - 0.5), fw * (lineW*2.0 + 1.0), abs(uvGrid));
                lines = max(lines, linesM);

                if (_GridAxisMode > 4.5 && _GridAxisMode < 5.5) {
                    layer = max(layer, linesM.x * colU * 1.5 * fadeOpacity);
                    layer = max(layer, linesM.y * colV * 1.5 * fadeOpacity);
                    return; 
                }

                layer = max(layer, lines.x * cU * fadeOpacity);
                layer = max(layer, lines.y * cV * fadeOpacity);

                if (_ShowDiagonals > 0.5) {
                    float d1 = abs(frac(uv.x - uv.y + 0.5) - 0.5);
                    float d2 = abs(frac(uv.x + uv.y + 0.5) - 0.5);
                    
                    float fwD1 = max(abs(ddx(uv.x - uv.y)) * screenStretch + abs(ddy(uv.x - uv.y)), 0.0001);
                    float fwD2 = max(abs(ddx(uv.x + uv.y)) * screenStretch + abs(ddy(uv.x + uv.y)), 0.0001);
                    
                    float lD1 = 1.0 - smoothstep(fwD1*max(0.01, lineW-0.5), fwD1*(lineW+1.0), d1);
                    float lD2 = 1.0 - smoothstep(fwD2*max(0.01, lineW-0.5), fwD2*(lineW+1.0), d2);
                    
                    layer = max(layer, max(lD1, lD2) * fixed4(1,1,1,1) * 0.35 * fadeOpacity);
                }
            }

            fixed4 frag (v2f i) : SV_Target {
                fixed4 col = tex2D(_MainTex, i.uv);
                
                // 1. THIS IS THE WORLD SPACE RAY DIRECTION
                float3 dir = UVToDir(i.uv);
                
                float3x3 rot = float3x3(_Rot0.xyz, _Rot1.xyz, _Rot2.xyz);
                
                // 2. THIS IS THE FIX: mul(dir, rot) correctly transforms World back to Local 
                float3 localDir = mul(dir, rot); 

                float latScreen = (0.5 - i.uv.y) * PI;
                float screenStretch = 1.0 / max(cos(latScreen), 0.0001);

                fixed4 gridLayer = fixed4(0,0,0,0);
                fixed4 vpLayer = fixed4(0,0,0,0);

                if (_UseGrid > 0.5)
                {
                    int mode = round(_GridAxisMode);
                    float lineW = _Thickness * 0.5;

                    if (mode == 6) {
                        float lon = (atan2(localDir.x, localDir.z) / PI) * _Subdivisions * 2.0; 
                        float lat = (asin(localDir.y) / (PI * 0.5)) * _Subdivisions;
                        
                        float2 uvSph = float2(lon, lat);
                        float2 uvGridSph = uvSph * 2.0;
                        float2 distSph = abs(frac(uvGridSph + 0.5) - 0.5);
                        
                        float2 fwSph = abs(ddx(uvGridSph)) * screenStretch + abs(ddy(uvGridSph));
                        fwSph = max(fwSph, 0.0001);
                        
                        float2 linesSph = 1.0 - smoothstep(fwSph * max(0.01, lineW - 0.5), fwSph * (lineW + 1.0), distSph);
                        
                        float2 idx = floor(uvGridSph + 0.5);
                        float2 isMajor = step(fmod(abs(idx), 2.0), 0.5);
                        float2 isZero = step(abs(idx), 0.1);
                        
                        fixed4 grey = fixed4(0.5, 0.5, 0.5, 1.0);
                        fixed4 cLon = lerp(grey, _ColorZ, isMajor.x);
                        fixed4 cLat = lerp(grey, _ColorY, isMajor.y);
                        
                        cLon = lerp(cLon, _ColorZ * 1.5, isZero.x);
                        cLat = lerp(cLat, _ColorY * 1.5, isZero.y);
                        
                        float2 linesM = 1.0 - smoothstep(fwSph * max(0.01, lineW*2.0 - 0.5), fwSph * (lineW*2.0 + 1.0), abs(uvGridSph));
                        linesSph = max(linesSph, linesM);
                        
                        gridLayer = max(gridLayer, linesSph.x * cLon);
                        gridLayer = max(gridLayer, linesSph.y * cLat);
                    } 
                    else 
                    {
                        float3 absDir = abs(localDir);
                        float maxDir = max(absDir.x, max(absDir.y, absDir.z));
                        
                        float3 mask = float3(1,1,1);
                        if (mode == 0) {
                            mask.x = step(maxDir - 0.0001, absDir.x);
                            mask.y = step(maxDir - 0.0001, absDir.y);
                            mask.z = step(maxDir - 0.0001, absDir.z);
                        } 
                        else if (mode == 1) { mask = float3(1,0,0); }
                        else if (mode == 2) { mask = float3(0,1,0); }
                        else if (mode == 3) { mask = float3(0,0,1); }

                        DrawPlane(localDir.z, localDir.y, localDir.x, _ColorY, _ColorZ, mask.x, lineW, screenStretch, gridLayer);
                        DrawPlane(localDir.x, localDir.z, localDir.y, _ColorZ, _ColorX, mask.y, lineW, screenStretch, gridLayer);
                        DrawPlane(localDir.x, localDir.y, localDir.z, _ColorY, _ColorX, mask.z, lineW, screenStretch, gridLayer);

                        if (mode >= 1 && mode <= 3) 
                        {
                            float horizonDepth = (mode == 1) ? absDir.x : (mode == 2) ? absDir.y : absDir.z;
                            fixed4 horizonColor = (mode == 1) ? _ColorX : (mode == 2) ? _ColorY : _ColorZ;
                            
                            float fwHz = abs(ddx(horizonDepth)) * screenStretch + abs(ddy(horizonDepth));
                            float hzThickness = fwHz * max(0.01, lineW * 4.0 + 1.0); 
                            
                            float hzLine = 1.0 - smoothstep(0.0, hzThickness, horizonDepth);
                            
                            gridLayer = max(gridLayer, hzLine * horizonColor);
                        }
                    }

                    float vpSize = 0.015; 
                    DrawPlusVP(localDir, float3(1,0,0), _ColorX, vpSize, screenStretch, vpLayer);
                    DrawPlusVP(localDir, float3(0,1,0), _ColorY, vpSize, screenStretch, vpLayer);
                    DrawPlusVP(localDir, float3(0,0,1), _ColorZ, vpSize, screenStretch, vpLayer);

                    if (_ShowDiagonals > 0.5 && mode != 6) {
                        fixed4 colXY = fixed4(1,1,0,1); 
                        fixed4 colXZ = fixed4(1,0,1,1); 
                        fixed4 colYZ = fixed4(0,1,1,1); 
                        
                        DrawPlusVP(localDir, float3(1,1,0), colXY, vpSize, screenStretch, vpLayer); DrawPlusVP(localDir, float3(-1,1,0), colXY, vpSize, screenStretch, vpLayer);
                        DrawPlusVP(localDir, float3(1,0,1), colXZ, vpSize, screenStretch, vpLayer); DrawPlusVP(localDir, float3(-1,0,1), colXZ, vpSize, screenStretch, vpLayer);
                        DrawPlusVP(localDir, float3(0,1,1), colYZ, vpSize, screenStretch, vpLayer); DrawPlusVP(localDir, float3(0,-1,1), colYZ, vpSize, screenStretch, vpLayer);
                    }
                }

                // 3. THIS IS THE FIX: Evaluate snapping entirely natively in WORLD SPACE (dir) 
                // This guarantees the visual ghost line matches the C# snapping vector mathematically.
                if (length(_GhostNormal.xyz) > 0.1)
                {
                    float ghostDist = abs(dot(dir, _GhostNormal.xyz));
                    float fwGhost = abs(ddx(ghostDist)) * screenStretch + abs(ddy(ghostDist));
                    float ghostLineW = _Thickness * 0.2 + 0.4;
                    float ghostLine = 1.0 - smoothstep(fwGhost * max(0.01, ghostLineW * 2.0 - 0.5), fwGhost * (ghostLineW * 2.0 + 1.0), ghostDist);
                    gridLayer = max(gridLayer, ghostLine * _GhostColor); 
                } 

                if (length(_TargetVP.xyz) > 0.1)
                {
                    float vpDot = abs(dot(dir, _TargetVP.xyz));
                    float vpSizeRef = 0.015;
                    float ringAngle = vpSizeRef * 3.5; 
                    float ringRadius = cos(ringAngle); 
                    
                    float ringDist = abs(vpDot - ringRadius);
                    float fwRing = abs(ddx(vpDot)) * screenStretch + abs(ddy(vpDot)); 
                    float ghostLineW = _Thickness * 0.2 + 0.4;
                    float ringLine = 1.0 - smoothstep(fwRing * max(0.01, ghostLineW * 2.0 - 0.5), fwRing * (ghostLineW * 2.0 + 1.0), ringDist);
                    gridLayer = max(gridLayer, ringLine * _GhostColor);
                }

                gridLayer.a = saturate(gridLayer.a);
                col.rgb = lerp(col.rgb, gridLayer.rgb, gridLayer.a * _Opacity);
                
                vpLayer.a = saturate(vpLayer.a);
                col.rgb = lerp(col.rgb, vpLayer.rgb, vpLayer.a * _Opacity * 1.5); 

                return col;
            }
            ENDCG
        }
    }
}