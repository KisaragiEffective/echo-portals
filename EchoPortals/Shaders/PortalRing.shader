// Portal ring with a level gauge .
// Dark notch = the ring's own bottom. White bar = where straight down is. Bar centred on the notch = level; it turns green within 1 deg.
// A ring lying flat (floor/ceiling) has no "down" in its plane: its bottom glows green when it is flat within 2 deg.
Shader "PortalLab/Ring"
{
    Properties
    {
        _Color ("Color", Color) = (1,1,1,1)
        _Level ("Level gauge", Float) = 1
    }
    SubShader
    {
        // no batching: the gauge needs the ring's own object space
        Tags { "RenderType"="Opaque" "Queue"="Geometry" "DisableBatching"="True" "VRCFallback"="Unlit" }
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"

            float4 _Color;
            float _Level;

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

            float wrap(float x) { return atan2(sin(x), cos(x)); }

            fixed4 frag (v2f i) : SV_Target
            {
                float3 c = _Color.rgb;
                if (_Level > 0.5)
                {
                    float a = atan2(i.obj.y, i.obj.x);                       // bottom of the ring = -90 deg
                    float3 dn = normalize(mul((float3x3)unity_WorldToObject, float3(0, -1, 0)));
                    float inPlane = length(dn.xy);                           // 1 = ring upright, 0 = ring lying flat
                    float3 green = float3(0.2, 1, 0.3);
                    if (inPlane > 0.25)
                    {
                        float ad = atan2(dn.y, dn.x);
                        float err = abs(wrap(ad + UNITY_HALF_PI));
                        if (abs(wrap(a - ad)) < 0.13) c = err < 0.0175 ? green : float3(1, 1, 1);
                    }
                    else if (inPlane < 0.035 && abs(wrap(a + UNITY_HALF_PI)) < 0.13) c = green;
                    if (abs(wrap(a + UNITY_HALF_PI)) < 0.03) c = float3(0.05, 0.05, 0.05);
                }
                return fixed4(c, 1);
            }
            ENDCG
        }
    }
}
