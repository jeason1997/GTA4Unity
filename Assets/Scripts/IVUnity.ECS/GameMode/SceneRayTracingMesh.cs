using System.Collections.Generic;
using UnityEngine;

namespace IVUnity.ECS.GameMode
{
    [DisallowMultipleComponent]
    [RequireComponent(typeof(MeshFilter), typeof(MeshRenderer))]
    [AddComponentMenu("GTA IV/Ray-Traced Scene Mesh")]
    public sealed class SceneRayTracingMesh : MonoBehaviour
    {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        internal static readonly HashSet<SceneRayTracingMesh> Active = new();
        internal MeshFilter Filter { get; private set; }
        internal MeshRenderer Renderer { get; private set; }

        private void OnEnable()
        {
            Filter = GetComponent<MeshFilter>();
            Renderer = GetComponent<MeshRenderer>();
            Active.Add(this);
        }

        private void OnDisable() => Active.Remove(this);
#endif
    }
}
