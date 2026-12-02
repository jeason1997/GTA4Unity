using System;
using Unity.Entities;
using Unity.Rendering;
using UnityEngine;

namespace IVUnity.ECS
{
    public sealed class FunlandLightmaps : ScriptableObject
    {
        public const string Resource = "FunlandLightmaps/Funland";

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
    }

    [MaterialProperty("_FunlandLightmapST")]
    public struct FunlandLightmapST : IComponentData
    {
        public Vector4 Value;
    }
}
