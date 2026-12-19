Shader "Genesis/Board Surface"
{
    Properties
    {
        _Color ("Color", Color) = (1,1,1,1)
        _Surface ("Surface detail", Float) = 0
        _Glow ("Emissive tint", Float) = 0
        _GridSize ("Sector size", Float) = 4
        _Plateau ("Plateau half extent", Vector) = (12,24,0,0)
        _Atmosphere ("Distant dust", Color) = (0.125,0.149,0.188,1)
        [Toggle] _ZWrite ("Depth write", Float) = 1
    }
    SubShader
    {
        Tags { "RenderType" = "Opaque" "Queue" = "Geometry" }
        Pass
        {
            Cull Back
            ZWrite [_ZWrite]
            Blend SrcAlpha OneMinusSrcAlpha

            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            half4 _Color, _Atmosphere;
            float4 _Plateau;
            float _Surface, _Glow, _GridSize;

            struct Varyings
            {
                float4 position : SV_POSITION;
                float3 world : TEXCOORD0;
                half3 normal : TEXCOORD1;
                float2 uv : TEXCOORD2;
            };

            Varyings vert(appdata_full vertex)
            {
                Varyings output;
                output.position = UnityObjectToClipPos(vertex.vertex);
                output.world = mul(unity_ObjectToWorld, vertex.vertex).xyz;
                output.normal = UnityObjectToWorldNormal(vertex.normal);
                output.uv = vertex.texcoord.xy;
                return output;
            }

            float Hash(float2 samplePosition)
            {
                float3 q = frac(float3(samplePosition.xyx) * 0.1031);
                q += dot(q, q.yzx + 33.33);
                return frac((q.x + q.y) * q.z);
            }

            float Noise(float2 samplePosition)
            {
                float2 cell = floor(samplePosition);
                float2 edge = frac(samplePosition);
                edge = edge * edge * (3 - 2 * edge);
                return lerp(lerp(Hash(cell), Hash(cell + float2(1, 0)), edge.x),
                            lerp(Hash(cell + float2(0, 1)), Hash(cell + 1), edge.x), edge.y);
            }

            half3 Stone(half3 tint, float3 world, half up)
            {
                float2 face = world.xz + world.y * float2(0.72, -0.54);
                float bulk = Noise(face * 0.14);
                float warp = Noise(face * 0.28 + 9);
                float grain = Noise(face * float2(2.7, 3.9));
                float wind = sin(dot(face, float2(0.44, 0.82)) + warp * 8 + bulk * 2);
                float fine = Noise(face * 11);
                float bands = sin(world.y * 7 + warp * 3);
                float chipped = 1 - smoothstep(0.05, 0.16, abs(grain - 0.32));
                float rock = 0.78 + bulk * 0.27 + wind * (0.045 + 0.055 * warp)
                    + grain * 0.11 - chipped * 0.05 + fine * 0.046;
                float strata = 0.76 + 0.16 * smoothstep(-0.55, 0.40, bands) + 0.14 * bulk + 0.08 * grain;
                half3 dust = lerp(half3(0.94, 0.91, 0.94), half3(1.04, 1.05, 1.02), bulk);
                return tint * dust * lerp(strata, rock, up);
            }

            half3 Engrave(half3 tint, float2 coord)
            {
                float2 cell = coord / _GridSize;
                float2 distanceToSeam = abs(frac(cell - 0.5) - 0.5) * _GridSize;
                float seam = min(distanceToSeam.x, distanceToSeam.y);
                float width = max(0.018, fwidth(seam));
                half groove = 1 - smoothstep(0.032, 0.032 + width, seam);
                half chamfer = smoothstep(0.020, 0.069, seam) * (1 - smoothstep(0.086, 0.116 + width, seam));
                half cross = (1 - smoothstep(0.20, 0.40, max(distanceToSeam.x, distanceToSeam.y))) * groove;
                half cellTone = Hash(floor(cell)) - 0.5;
                return tint * (0.99 - groove * 0.35 + chamfer * 0.075 + cellTone * 0.044)
                    + cross * half3(0.13, 0.115, 0.085);
            }

            half4 frag(Varyings input) : SV_Target
            {
                if (_Surface < -0.5)
                {
                    half2 offset = input.uv * 2 - 1;
                    half alpha = (1 - smoothstep(0.04, 1.0, dot(offset, offset))) * _Color.a;
                    return half4(_Color.rgb, alpha);
                }

                half3 normal = normalize(input.normal);
                half3 key = half3(-0.48, 0.79, -0.38);
                half sun = saturate(dot(normal, key));
                half bounce = saturate(dot(normal, half3(0.49, 0.25, 0.83)));
                half up = saturate(normal.y);
                half3 tint = _Color.rgb;
                half3 shade = half3(0.40, 0.46, 0.59)
                    + sun * half3(0.78, 0.66, 0.48)
                    + bounce * half3(0.08, 0.11, 0.14);

                bool stone = (_Surface > 0.5 && _Surface < 2.5) || _Surface > 3.5;
                if (stone)
                    tint = Stone(tint, input.world, up);

                if (_Surface > 1.5 && _Surface < 2.5 && normal.y > 0.91)
                    tint = Engrave(tint, input.world.xz);

                half highlight = 0;
                if (_Surface > 2.5 && _Surface < 3.5)
                {
                    float2 face = input.world.xz + input.world.y * float2(0.68, 0.41);
                    half wear = Noise(face * 7.3);
                    half scratches = Noise(face * float2(45, 2.6));
                    tint *= 0.91 + wear * 0.16 + scratches * 0.065;
                    tint = lerp(tint, tint * half3(1.14, 0.85, 0.70), saturate((wear - 0.67) * 1.7));
                    half3 halfVector = normalize(key + normalize(_WorldSpaceCameraPos.xyz - input.world));
                    highlight = pow(saturate(dot(normal, halfVector)), 24) * (0.07 + wear * 0.12);
                }

                half3 lit = tint * lerp(shade, half3(1, 1, 1), saturate(_Glow))
                    + tint * _Glow * 0.19 + highlight * half3(1.0, 0.91, 0.75);
                if (_Surface > 3.5)
                {
                    float2 beyond = max(abs(float2(input.world.x, -input.world.z) - _Plateau.xy) - _Plateau.xy, 0);
                    float distance = length(beyond);
                    half dust = smoothstep(4, 43, distance) * 0.78 + saturate((-input.world.y - 3.2) * 0.047);
                    lit = lerp(lit, _Atmosphere.rgb, saturate(dust));
                }
                return half4(lit, _Color.a);
            }
            ENDCG
        }
    }
}
