Shader "Hidden/GTA IV/RemixAutoPbrMask"
{
 Properties { _MainTex ("Roughness", 2D) = "white" {} }
 SubShader { Pass {
 Cull Off ZWrite Off ZTest Always
 CGPROGRAM
 #pragma vertex vert_img
 #pragma fragment frag
 #include "UnityCG.cginc"
 sampler2D _MainTex;
 half4 frag(v2f_img v) : SV_Target { return half4(0, 1, 1, 1-tex2D(_MainTex,v.uv).r); }
 ENDCG
 } }
}
