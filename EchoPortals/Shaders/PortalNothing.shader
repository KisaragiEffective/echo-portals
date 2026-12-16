// Draws nothing: the portal copy's slots whose real material cannot be cut (custom eye/stencil shaders).
Shader "PortalLab/Nothing"
{
    SubShader
    {
        Tags { "Queue" = "Geometry" "RenderType" = "Opaque" "VRCFallback" = "Hidden" }
        Pass
        {
            ColorMask 0
            ZWrite Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"
            float4 vert(float4 v : POSITION) : SV_POSITION { return float4(0, 0, -2, 1); }   // outside the clip volume
            fixed4 frag() : SV_Target { return 0; }
            ENDCG
        }
    }
}
