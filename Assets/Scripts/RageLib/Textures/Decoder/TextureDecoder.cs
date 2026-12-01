using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using UnityEngine;

namespace RageLib.Textures.Decoder
{
    public class TextureDecoder
    {
        public static RageUnityTexture Decode(Texture texture, int level = 0)
        {
            var texture2D = new RageUnityTexture(
                (int)texture.GetWidth(level),
                (int)texture.GetHeight(level),
                UnityEngine.TextureFormat.DXT1,
                level > 0);

            switch (texture.TextureType)
            {
                case TextureType.DXT1:
                    texture2D.format = UnityEngine.TextureFormat.DXT1;
                    break;
                case TextureType.DXT3:
                    texture2D.format = UnityEngine.TextureFormat.DXT5;
                    break;
                case TextureType.DXT5:
                    texture2D.format = UnityEngine.TextureFormat.DXT5;
                    break;
                case TextureType.A8R8G8B8:
                    texture2D.format = UnityEngine.TextureFormat.RGBA32;
                    break;
                case TextureType.L8:
                    texture2D.format = UnityEngine.TextureFormat.RGBA32;
                    break;
            }

            texture2D.textureFile = texture;
            texture2D.rageTextureType = texture.TextureType;
            texture2D.level = level;
            texture2D.name = $"{texture.Name}@{texture.TextureType.ToString()}";

            return texture2D;
        }

        public static Color32[] DecodeBlocks(NativeArray<byte> data, int width, int height, TextureType type)
        {
            return DecodeBlocks(data.AsReadOnlySpan(), width, height, type, 0);
        }

        internal static Color32[] DecodeBlocks(ReadOnlySpan<byte> data, int width, int height, TextureType type,
            int downsampleLevels)
        {
            int step = 1 << downsampleLevels;
            int outputWidth = (width + step - 1) >> downsampleLevels;
            int outputHeight = (height + step - 1) >> downsampleLevels;
            var pixels = new Color32[checked(outputWidth * outputHeight)];
            // One row of 4x4 blocks contributes to at most two reduced rows (step >= 2).
            var sums = step == 1 ? null : new PixelSum[2 * outputWidth];
            int nextOutputRow = 0;
            bool dxt1 = type == TextureType.DXT1;
            var palette = new Color32[4];
            var alphas = new byte[8];
            int offset = 0;
            for (int y = 0; y < height; y += 4)
            {
                for (int x = 0; x < width; x += 4)
                {
                    DecodeBlock(data, offset, dxt1, type, palette, alphas, out int colorOffset, out ulong alphaIndices);
                    for (int dy = 0; dy < 4 && y + dy < height; dy++)
                    for (int dx = 0; dx < 4 && x + dx < width; dx++)
                    {
                        int i = 4 * dy + dx;
                        Color32 color = palette[(data[colorOffset + 4 + dy] >> (2 * dx)) & 3];
                        if (type == TextureType.DXT3)
                            color.a = (byte)(((data[offset + i / 2] >> (4 * (i % 2))) & 15) * 17);
                        if (type == TextureType.DXT5)
                            color.a = alphas[(int)(alphaIndices >> (3 * i)) & 7];
                        if (sums == null)
                            pixels[(y + dy) * width + x + dx] = color;
                        else
                        {
                            int row = ((y + dy) >> downsampleLevels) & 1;
                            sums[row * outputWidth + ((x + dx) >> downsampleLevels)].Add(color);
                        }
                    }
                    offset += dxt1 ? 8 : 16;
                }

                if (sums == null) continue;
                int completedRows = y + 4 >= height ? outputHeight : (y + 4) >> downsampleLevels;
                for (; nextOutputRow < completedRows; nextOutputRow++)
                {
                    int rows = Math.Min(step, height - nextOutputRow * step);
                    for (int column = 0; column < outputWidth; column++)
                    {
                        ref var sum = ref sums[(nextOutputRow & 1) * outputWidth + column];
                        int columns = Math.Min(step, width - column * step);
                        pixels[nextOutputRow * outputWidth + column] = sum.Average(rows * columns);
                        sum = default;
                    }
                }
            }
            return pixels;
        }

        private struct PixelSum
        {
            private int r, g, b, a;

            public void Add(Color32 color)
            {
                r += color.r;
                g += color.g;
                b += color.b;
                a += color.a;
            }

            public Color32 Average(int count) =>
                new Color32((byte)(r / count), (byte)(g / count), (byte)(b / count), (byte)(a / count));
        }

        private static void DecodeBlock(ReadOnlySpan<byte> data, int offset, bool dxt1, TextureType type,
            Color32[] palette, byte[] alphas, out int colorOffset, out ulong alphaIndices)
        {
            colorOffset = offset + (dxt1 ? 0 : 8);
            int c0 = data[colorOffset] | data[colorOffset + 1] << 8;
            int c1 = data[colorOffset + 2] | data[colorOffset + 3] << 8;
            palette[0] = FromRgb565(c0);
            palette[1] = FromRgb565(c1);
            if (!dxt1 || c0 > c1)
            {
                palette[2] = Blend(palette[0], palette[1], 2, 1);
                palette[3] = Blend(palette[0], palette[1], 1, 2);
            }
            else
            {
                palette[2] = Blend(palette[0], palette[1], 1, 1);
                palette[3] = new Color32(0, 0, 0, 0);
            }

            alphaIndices = 0;
            if (type == TextureType.DXT5)
            {
                int a0 = alphas[0] = data[offset];
                int a1 = alphas[1] = data[offset + 1];
                int steps = a0 > a1 ? 7 : 5;
                for (int step = 1; step < steps; step++)
                    alphas[step + 1] = (byte)(((steps - step) * a0 + step * a1) / steps);
                if (steps == 5)
                {
                    alphas[6] = 0;
                    alphas[7] = 255;
                }
                for (int i = 0; i < 6; i++)
                    alphaIndices |= (ulong)data[offset + 2 + i] << (8 * i);
            }
        }

        private static Color32 FromRgb565(int value)
        {
            int r = (value >> 11) & 31;
            int g = (value >> 5) & 63;
            int b = value & 31;
            return new Color32((byte)((r << 3) | (r >> 2)), (byte)((g << 2) | (g >> 4)),
                (byte)((b << 3) | (b >> 2)), 255);
        }

        private static Color32 Blend(Color32 a, Color32 b, int wa, int wb)
        {
            int total = wa + wb;
            return new Color32((byte)((a.r * wa + b.r * wb) / total),
                (byte)((a.g * wa + b.g * wb) / total), (byte)((a.b * wa + b.b * wb) / total), 255);
        }

        public static void ConvertDXT3ToDXT5(NativeArray<byte> native)
        {
            new DXT3ToDXT5Job { Data = native }
                .Schedule(native.Length / 16, 64)
                .Complete();
        }

        public static byte[] ConvertDXT3ToDXT5(byte[] data)
        {
            var native = new NativeArray<byte>(data, Allocator.TempJob);
            ConvertDXT3ToDXT5(native);
            native.CopyTo(data);
            native.Dispose();
            return data;
        }

        [BurstCompile]
        struct DXT3ToDXT5Job : IJobParallelFor
        {
            [NativeDisableParallelForRestriction]
            public NativeArray<byte> Data;

            public void Execute(int blockIndex)
            {
                int i = blockIndex * 16;
                ulong packed = 0;

                for (int j = 0; j < 16; ++j)
                {
                    int s = 1 | ((j & 1) << 2);
                    int c = (Data[i + (j >> 1)] >> s) & 0x7;

                    if (c == 0) c = 1;
                    else if (c == 7) c = 0;
                    else c = 8 - c;

                    packed |= ((ulong)c << (3 * j));
                }

                Data[i + 0] = 0xff;
                Data[i + 1] = 0x00;

                for (int j = 0; j < 6; ++j)
                {
                    Data[i + 2 + j] = (byte)((packed >> (j << 3)) & 0xff);
                }
            }
        }
    }
}
