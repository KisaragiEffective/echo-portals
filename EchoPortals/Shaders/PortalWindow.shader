// See-through window for a portal disc . The disc sits in its portal's plane (object space = portal space).
// A camera behind the OTHER portal renders, from the viewer's mapped eye and looking straight along +z, into _MainTex.
// Per pixel: ray from the viewer's eye (object space) to this point, projected with that camera's fixed FOV -> uv.
// Never drawn into its own render texture (that camera's target size is unique: _RTSize).
Shader "PortalLab/Window"
{
    Properties
    {
        _MainTex ("View through the other portal", 2D) = "black" {}
        _TanHalfFov ("tan(fov/2) of the window camera", Float) = 1.428148
        _RTSize ("Window camera target size (px)", Float) = 1023
        _ZTest ("ZTest (4 = normal, 8 = always on top)", Float) = 4
    }
    SubShader
    {
        Tags { "RenderType"="Opaque" "Queue"="Geometry" "VRCFallback"="Hidden" }
        Cull Off
        ZWrite On
        ZTest [_ZTest]
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float _TanHalfFov, _RTSize;

            struct appdata { float4 vertex : POSITION; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct v2f { float4 pos : SV_POSITION; float3 obj : TEXCOORD0; UNITY_VERTEX_OUTPUT_STEREO };

            v2f vert (appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.obj = v.vertex.xyz;
                return o;
            }

            fixed4 frag (v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                if (abs(_ScreenParams.x - _RTSize) < 0.5 && abs(_ScreenParams.y - _RTSize) < 0.5) discard;   // inside the window camera itself
                float3 eye = mul(unity_WorldToObject, float4(_WorldSpaceCameraPos, 1)).xyz;
                float3 d = i.obj - eye;
                if (d.z <= 0.001) discard;                       // seen from behind the portal: no window
                float2 uv = 0.5 + 0.5 * d.xy / (d.z * _TanHalfFov);
                if (any(uv < 0) || any(uv > 1)) discard;
                return fixed4(tex2D(_MainTex, uv).rgb, 1);
            }
            ENDCG
        }
    }
}
