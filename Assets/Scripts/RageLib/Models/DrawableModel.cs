using System.Collections;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using IVUnity.ECS;
using IVUnity.Resolver;
using RageLib.Textures;
using RageLib.Textures.Decoder;
using RageLib.Textures.Resource;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

internal enum ModelTextureUsage { Color, Normal, Mask }

public class Model3DGroup : GeometryModel3D
{
    public List<GeometryModel3D> Children = new List<GeometryModel3D>();
}

public class MeshGeometry3D
{
    public Vector3[] positions;
    public Vector3[] normals;
    public Vector2[] textureCoordinates;
    public Color32[] colors;
    public int[] triangleIndices;
    public BoneWeight[] boneWeights;

    [StructLayout(LayoutKind.Sequential)]
    struct SkinnedStream0
    {
        public Vector3 pos;
        public Vector3 nrm;
        public Vector4 tan;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SkinnedStream1
    {
        public Vector2 uv;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SkinnedStream2
    {
        public Color32 color;
    }

    public Mesh GetUnityMesh(bool calculateTangents = false, int terrainLayers = 0)
    {
        var mesh = new Mesh();
        if (boneWeights != null && boneWeights.Length == positions.Length)
            return BuildSkinnedMesh(mesh);

        if (positions != null) mesh.SetVertices(positions);
        if (normals != null && normals.Length == positions.Length) mesh.SetNormals(normals);
        if (textureCoordinates != null && textureCoordinates.Length == positions.Length) mesh.SetUVs(0, textureCoordinates);
        if (terrainLayers >= 2)
            mesh.SetColors(GetLayeredTerrainWeights(terrainLayers));
        else if (colors != null && colors.Length == positions.Length)
            mesh.SetColors(colors);
        if (triangleIndices != null) mesh.SetIndices(triangleIndices, MeshTopology.Triangles, 0);
        if (calculateTangents && normals?.Length == positions?.Length &&
            textureCoordinates?.Length == positions?.Length && triangleIndices is { Length: > 0 })
            mesh.RecalculateTangents();
        mesh.RecalculateBounds();
        mesh.UploadMeshData(true);
        return mesh;
    }

    private Color[] GetLayeredTerrainWeights(int layers)
    {
        var weights = new Color[positions.Length];
        for (int i = 0; i < weights.Length; i++)
        {
            Color source = colors != null && i < colors.Length ? colors[i] : Color.clear;
            float top = layers >= 4 ? source.b : 0f;
            float middle = layers >= 3 ? source.g * (1f - top) : 0f;
            float bottom = source.r * (1f - top - middle);
            // RAGE layers use successive lerps. LayeredLit takes each upper
            // layer's coverage directly, with the main layer filling the rest.
            weights[i] = new Color(bottom, middle, top, 1f);
        }
        return weights;
    }

    Mesh BuildSkinnedMesh(Mesh mesh)
    {
        int vertexCount = positions.Length;

        // Compute tangents on a temp mesh to avoid polluting our final mesh state
        Vector4[] tangents;
        if (normals != null && normals.Length == vertexCount && textureCoordinates != null)
        {
            var tmp = new Mesh();
            tmp.SetVertices(positions);
            tmp.SetNormals(normals);
            tmp.SetUVs(0, textureCoordinates);
            if (triangleIndices != null) tmp.SetIndices(triangleIndices, MeshTopology.Triangles, 0);
            tmp.RecalculateTangents();
            tangents = tmp.tangents;
            Object.Destroy(tmp);
        }
        else
        {
            tangents = new Vector4[vertexCount];
            for (int i = 0; i < vertexCount; i++)
                tangents[i] = new Vector4(1, 0, 0, 1);
        }

        // Compute deformation requires:
        //   Stream 0: Position(Float32x3) + Normal(Float32x3) + Tangent(Float32x4) ONLY
        //   Stream 1+: everything else (UVs, colors, etc.)
        mesh.SetVertexBufferParams(vertexCount,
            new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3, 0),
            new VertexAttributeDescriptor(VertexAttribute.Normal, VertexAttributeFormat.Float32, 3, 0),
            new VertexAttributeDescriptor(VertexAttribute.Tangent, VertexAttributeFormat.Float32, 4, 0),
            new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2, 1),
            new VertexAttributeDescriptor(VertexAttribute.Color, VertexAttributeFormat.UNorm8, 4, 2));

        var s0 = new NativeArray<SkinnedStream0>(vertexCount, Allocator.Temp);
        var s1 = new NativeArray<SkinnedStream1>(vertexCount, Allocator.Temp);
        var s2 = new NativeArray<SkinnedStream2>(vertexCount, Allocator.Temp);

        for (int i = 0; i < vertexCount; i++)
        {
            s0[i] = new SkinnedStream0
            {
                pos = positions[i],
                nrm = normals != null ? normals[i] : Vector3.up,
                tan = tangents[i],
            };
            s1[i] = new SkinnedStream1
            {
                uv = textureCoordinates != null ? textureCoordinates[i] : Vector2.zero,
            };
            s2[i] = new SkinnedStream2
            {
                color = colors != null && i < colors.Length ? colors[i] : new Color32(255, 255, 255, 255),
            };
        }

        mesh.SetVertexBufferData(s0, 0, 0, vertexCount, 0);
        mesh.SetVertexBufferData(s1, 0, 0, vertexCount, 1);
        mesh.SetVertexBufferData(s2, 0, 0, vertexCount, 2);
        s0.Dispose();
        s1.Dispose();
        s2.Dispose();

        if (triangleIndices != null)
            mesh.SetIndices(triangleIndices, MeshTopology.Triangles, 0);

        // Use modern SetBoneWeights API — stored in separate buffer, won't touch vertex streams
        var bonesPerVertex = new NativeArray<byte>(vertexCount, Allocator.Temp);
        var weights = new NativeArray<BoneWeight1>(vertexCount * 4, Allocator.Temp);
        int wi = 0;
        for (int i = 0; i < vertexCount; i++)
        {
            var bw = boneWeights[i];
            byte count = 0;
            if (bw.weight0 > 0) { weights[wi++] = new BoneWeight1 { boneIndex = bw.boneIndex0, weight = bw.weight0 }; count++; }
            if (bw.weight1 > 0) { weights[wi++] = new BoneWeight1 { boneIndex = bw.boneIndex1, weight = bw.weight1 }; count++; }
            if (bw.weight2 > 0) { weights[wi++] = new BoneWeight1 { boneIndex = bw.boneIndex2, weight = bw.weight2 }; count++; }
            if (bw.weight3 > 0) { weights[wi++] = new BoneWeight1 { boneIndex = bw.boneIndex3, weight = bw.weight3 }; count++; }
            bonesPerVertex[i] = count;
        }
        mesh.SetBoneWeights(bonesPerVertex, weights.GetSubArray(0, wi));
        bonesPerVertex.Dispose();
        weights.Dispose();

        mesh.RecalculateBounds();
        mesh.UploadMeshData(false);
        return mesh;
    }
}

public class GeometryModel3D
{
    public MeshGeometry3D geometry;
    public RageMaterial material;
    public GeometryModel3D() { }
    public GeometryModel3D(MeshGeometry3D geometry, RageMaterial material)
    {
        this.geometry = geometry;
        this.material = material;
    }
}

[System.Serializable]
public class RageMaterial
{
    public RageMaterial(string shaderName, string textureName, RageUnityTexture mainTex)
    {
        this.shaderName = shaderName;
        this.textureName = textureName;
        this.mainTex = mainTex;
    }

    public RageUnityTexture mainTex;
    public RageUnityTexture normalTex;
    public RageUnityTexture specularTex;
    public string shaderName;
    public bool alphaEmission;
    public float emissiveMultiplier;
    public string textureName;
    public string normalTextureName;
    public string specularTextureName;

    // Multi-layer terrain shaders (gta_terrain_va_3lyr / 4lyr) carry their additional
    // diffuse layers here. Index 0 mirrors mainTex / textureName for the base layer; the
    // terrain Unity shaders read indices 1..3 directly.
    public RageUnityTexture[] layerTextures;
    public string[]           layerTextureNames;
}

[System.Serializable]
public class RageUnityTexture
{
    private static readonly Unity.Profiling.ProfilerMarker UploadTexture = new("GTA4.UploadMapTexture");
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Texture2D, object> OpaqueTextures = new();
    private static readonly object OpaqueMarker = new();

    internal static bool IsVerifiedOpaque(Texture2D texture) =>
        texture != null && OpaqueTextures.TryGetValue(texture, out _);

    private static bool HasOpaqueBc1Blocks(NativeArray<byte> data)
    {
        if (data.Length == 0 || data.Length % 8 != 0) return false;
        var blocks = MemoryMarshal.Cast<byte, ulong>(data.AsReadOnlySpan());
        for (int i = 0; i < blocks.Length; i++)
        {
            ulong block = blocks[i];
            // In BC1's three-color mode, selector 3 supplies transparent black.
            if ((ushort)block <= (ushort)(block >> 16) &&
                (block & (block >> 1) & 0x5555555500000000UL) != 0)
                return false;
        }
        return true;
    }

    public RageUnityTexture(int width, int height, TextureFormat format, bool mipChain)
    {
        this.width = width;
        this.height = height;
        this.format = format;
        this.mipChain = mipChain;
    }

    public string name;
    public int level;
    public int width;
    public int height;
    public TextureFormat format;
    public TextureType rageTextureType;
    internal ModelTextureUsage usage;
    private bool IsLinear => usage != ModelTextureUsage.Color;
    public bool mipChain;
    public RageLib.Textures.Texture textureFile;

    // Cache the materialized Unity Texture2D so subsequent callers receive the SAME
    // instance. Without this, every GetUnityTexture() call allocated a fresh Texture2D
    // and uploaded pixels to the GPU again — which broke any caller that deduped
    // materials by Texture2D reference (each submesh got a unique Texture2D → unique
    // MaterialKey → unique Material → unique BatchMaterialID, exhausting Unity's BRG
    // material pool and silently dropping meshes from the render).
    private Texture2D cached;
    private bool uploadedPixelData;
    public bool HasPixelData => textureFile != null || (uploadedPixelData && cached != null);

    // A long road strip or foliage atlas can retain more detail than a square
    // texture for the same decoded pixel count on devices without native DXT.
    public Texture2D GetUnityTexture()
    {
        GameSettings.Initialize();
        return GetUnityTexture(GameSettings.Profile.decodedTexturePixels, GameSettings.Profile.decodedTextureEdge);
    }

    internal Texture2D GetUnityTexture(int maxDecodedPixels, int maxDecodedEdge)
    {
        if (cached != null) return cached;

        using var upload = UploadTexture.Auto();
        bool decodeBlocks = textureFile != null &&
                            (format == TextureFormat.DXT1 || format == TextureFormat.DXT5) &&
                            !SystemInfo.SupportsTextureFormat(format);
        if (textureFile != null && usage == ModelTextureUsage.Normal && MaterialResolver.UsesHardwareMaterials &&
            (format is TextureFormat.DXT1 or TextureFormat.DXT5 || rageTextureType == TextureType.A8R8G8B8))
            return CacheTexture(CreateHardwareNormalTexture(maxDecodedPixels, maxDecodedEdge));
        if (textureFile != null && TryCreateFilteredTexture(decodeBlocks, out var filtered))
            return CacheTexture(filtered);
        int uploadLevel = level;
        int sourceWidth = width;
        int sourceHeight = height;
        int downsampleLevels = 0;
        bool uploadMipChain = mipChain;
        if (decodeBlocks && maxDecodedPixels > 0 && maxDecodedEdge > 0)
        {
            (uploadLevel, downsampleLevels) = SelectDecodedMip(maxDecodedPixels, maxDecodedEdge);
            sourceWidth = (int)textureFile.GetWidth(uploadLevel);
            sourceHeight = (int)textureFile.GetHeight(uploadLevel);
            uploadMipChain = true;
        }
        int sampleStep = 1 << downsampleLevels;
        int uploadWidth = (sourceWidth + sampleStep - 1) >> downsampleLevels;
        int uploadHeight = (sourceHeight + sampleStep - 1) >> downsampleLevels;
        Color32[] pixels = decodeBlocks ? TextureDecoder.DecodeBlocks(textureFile.GetMipSpan(uploadLevel),
            sourceWidth, sourceHeight, rageTextureType, downsampleLevels) : null;
        var texture = new Texture2D(uploadWidth, uploadHeight,
            decodeBlocks ? TextureFormat.RGBA32 : format, uploadMipChain, IsLinear);
        texture.name = name;

        if (textureFile != null)
        {
            if (decodeBlocks)
            {
                texture.SetPixels32(pixels);
                SetTextureFiltering(texture);
            }
            else
            {
                using var native = textureFile.GetTextureDataNative(uploadLevel, Allocator.TempJob);
                if (rageTextureType == TextureType.DXT3)
                    TextureDecoder.ConvertDXT3ToDXT5(native);
                texture.LoadRawTextureData(native);
                if (format == TextureFormat.DXT1 &&
                    MaterialResolver.UsesHardwareMaterials && HasOpaqueBc1Blocks(native))
                    OpaqueTextures.Add(texture, OpaqueMarker);
            }
        }

        texture.Apply(decodeBlocks && uploadMipChain, true);
        return CacheTexture(texture);
    }

    private Texture2D CreateHardwareNormalTexture(int maxPixels, int maxEdge)
    {
        // HDRP expects Unity's normal representation. The source encodes X in red
        // or alpha and uses the opposite tangent-space Y convention.
        bool compressed = format is TextureFormat.DXT1 or TextureFormat.DXT5;
        var (mip, downsample) = compressed && maxPixels > 0 && maxEdge > 0
            ? SelectDecodedMip(maxPixels, maxEdge) : (level, 0);
        int sourceWidth = (int)textureFile.GetWidth(mip);
        int sourceHeight = (int)textureFile.GetHeight(mip);
        var data = textureFile.GetMipSpan(mip);
        var pixels = compressed
            ? TextureDecoder.DecodeBlocks(data, sourceWidth, sourceHeight, rageTextureType, downsample)
            : MemoryMarshal.Cast<byte, Color32>(data).ToArray();
        for (int i = 0; i < pixels.Length; i++)
        {
            var pixel = pixels[i];
            byte x = pixel.a + pixel.r <= 255 ? pixel.a : pixel.r;
            pixels[i] = new Color32(x, (byte)(255 - pixel.g), 255, 255);
        }
        int step = 1 << downsample;
        var texture = new Texture2D((sourceWidth + step - 1) / step, (sourceHeight + step - 1) / step,
            TextureFormat.RGBA32, true, true) { name = name };
        texture.SetPixels32(pixels);
        SetTextureFiltering(texture);
        texture.Apply(true, true);
        return texture;
    }

    private Texture2D CacheTexture(Texture2D texture)
    {
        cached = texture;
        uploadedPixelData = textureFile != null;
        // A cached Unity texture no longer needs its source WTD and backing byte arrays.
        if (GameSettings.Profile.conserveTextureMemory) textureFile = null;
        return cached;
    }

    private (int mip, int downsample) SelectDecodedMip(int maxPixels, int maxEdge)
    {
        if (maxPixels < 1 || maxEdge < 1) throw new System.ArgumentOutOfRangeException();
        int mip = level, downsample = 0;
        int w = width, h = height;
        int endMip = level + CountAvailableCompressedMips();
        while (w > maxEdge || h > maxEdge || (long)w * h > maxPixels)
        {
            if (mip + 1 < endMip)
            {
                mip++;
                w = (int)textureFile.GetWidth(mip);
                h = (int)textureFile.GetHeight(mip);
            }
            else
            {
                // Single-mip textures are averaged directly into the bounded output image.
                downsample++;
                w = (w + 1) / 2;
                h = (h + 1) / 2;
            }
        }
        return (mip, downsample);
    }

    private int CountAvailableCompressedMips()
    {
        long availableBytes = System.Math.Min(textureFile.TextureDataLength,
            textureFile.TextureData.LongLength - textureFile.TextureDataOffset);
        int validMipCount = 0;
        long bytes = 0;
        for (int sourceMip = 0; sourceMip < textureFile.Levels; sourceMip++)
        {
            uint mipWidth = textureFile.GetWidth(sourceMip);
            uint mipHeight = textureFile.GetHeight(sourceMip);
            if (mipWidth < 4 || mipHeight < 4 || mipWidth % 4 != 0 || mipHeight % 4 != 0) break;

            bytes += textureFile.GetTextureDataSize(sourceMip);
            if (bytes > availableBytes) break;
            if (sourceMip >= level) validMipCount++;
        }
        return validMipCount;
    }

    private bool TryCreateFilteredTexture(bool decodeBlocks, out Texture2D texture)
    {
        texture = null;
        bool compressed = format == TextureFormat.DXT1 || format == TextureFormat.DXT5;
        if (compressed)
        {
            if (decodeBlocks) return false;
            int validMipCount = CountAvailableCompressedMips();
            if (validMipCount < 2) return false;

            texture = new Texture2D(width, height, format, validMipCount, IsLinear);
            bool opaque = format == TextureFormat.DXT1 && MaterialResolver.UsesHardwareMaterials;
            for (int mip = 0; mip < validMipCount; mip++)
            {
                using var data = textureFile.GetTextureDataNative(level + mip, Allocator.TempJob);
                if (rageTextureType == TextureType.DXT3)
                    TextureDecoder.ConvertDXT3ToDXT5(data);
                texture.SetPixelData(data, mip);
                if (opaque) opaque = HasOpaqueBc1Blocks(data);
            }
            if (opaque) OpaqueTextures.Add(texture, OpaqueMarker);
            texture.Apply(false, true);
        }
        else
        {
            if (rageTextureType != TextureType.A8R8G8B8) return false;

            texture = new Texture2D(width, height, format, true, IsLinear);
            using var data = textureFile.GetTextureDataNative(level, Allocator.TempJob);
            texture.SetPixelData(data, 0);
            texture.Apply(true, true);
        }

        texture.name = name;
        SetTextureFiltering(texture);
        return true;
    }

    private static void SetTextureFiltering(Texture2D texture)
    {
        texture.filterMode = FilterMode.Trilinear;
        texture.anisoLevel = 8;
    }
}
