using System;
using System.Collections.Generic;
using UnityEngine;

namespace IVUnity.ECS
{
    [Serializable]
    public sealed class RayTracedGiBake
    {
        public const string Folder = "GTAIVRayTracedGI";
        public const int Version = 1, ProbeCells = 16, Width = ProbeCells + 1, Directions = 6;
        public const int Height = Width * LightingBake.Layers * Directions, TileBytes = Width * Height * 4;
        public const int BounceCount = 3;
        public Vector3 sun;
        public Color sunColor;
        public int version;
        public int bounces;
        public Vector2Int[] tiles;

        public bool Matches(LightingBake shadows)
        {
            float peak = sunColor.maxColorComponent;
            if (version != Version || bounces != BounceCount || !(Vector3.Distance(sun, shadows.sun) <= 0.0001f) ||
                !(peak > 0 && peak <= 65504) ||
                tiles == null || tiles.Length != shadows.tiles.Length)
                return false;
            return new HashSet<Vector2Int>(tiles).SetEquals(shadows.tiles);
        }
    }
}
