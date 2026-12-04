Shader "Hidden/GTA IV/MaskEmission"
{
    Properties { _MainTex ("Source", 2D) = "white" {} }
    SubShader
    {
        Pass
        {
            Cull Off
            ZWrite Off
            ZTest Always

            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;

            half4 frag(v2f_img input) : SV_Target
            {
                half4 source = tex2D(_MainTex, input.uv);
                return half4(source.rgb * source.a, 1.0h);
            }
            ENDCG
        }
    }
}
