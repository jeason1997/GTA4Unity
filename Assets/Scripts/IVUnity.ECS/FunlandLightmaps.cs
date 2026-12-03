using System;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
using UnityEngine;

namespace IVUnity.ECS
{
    public sealed class FunlandLightmaps : ScriptableObject
    {
        public const string Resource = "FunlandLightmaps/Funland";
        public const string HdrpResource = "HdrpFunlandLightmaps/Funland";

        [Serializable]
        public struct Entry
        {
            public Vector3 position;
            public Quaternion rotation;
            public Vector3 scale;
            public Mesh mesh;
            public Material material;
            public Vector4 lightmapST;
        }

        public Entry[] entries;
        public bool indirectOnly;
    }

    [MaterialProperty("_FunlandLightmapST")]
    public struct FunlandLightmapST : IComponentData
    {
        public Vector4 Value;
    }

    [MaterialProperty("unity_LightmapST")]
    internal struct FunlandHdrpLightmapST : IComponentData
    {
        public float4 Value;
    }

    [MaterialProperty("unity_LightmapIndex")]
    internal struct FunlandHdrpLightmapIndex : IComponentData
    {
        public float4 Value;
    }
}
