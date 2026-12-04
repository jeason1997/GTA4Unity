/**********************************************************************\

 RageLib - Textures
 Copyright (C) 2008  Arushan/Aru <oneforaru at gmail.com>

 This program is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.

 This program is distributed in the hope that it will be useful,
 but WITHOUT ANY WARRANTY; without even the implied warranty of
 MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 GNU General Public License for more details.

 You should have received a copy of the GNU General Public License
 along with this program.  If not, see <http://www.gnu.org/licenses/>.

\**********************************************************************/

using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using RageLib.Textures.Decoder;
using RageLib.Textures.Encoder;
using RageLib.Textures.Resource;

namespace RageLib.Textures
{
    public class Texture : IDisposable
    {
        public const int ThumbnailSize = 32;

        private RageUnityTexture _thumbnailCache;
        private RageUnityTexture _modelTexture;
        private RageUnityTexture _modelNormal;
        private RageUnityTexture _modelMask;
        private static readonly Dictionary<(Hash128, uint, uint, TextureType, int, ModelTextureUsage), RageUnityTexture> modelTextures = new();

        internal Texture(TextureInfo info)
        {
            Name = info.Name;
            Width = info.Width;
            Height = info.Height;

            switch (info.Format)
            {
                case D3DFormat.DXT1:
                    TextureType = TextureType.DXT1;
                    break;
                case D3DFormat.DXT3:
                    TextureType = TextureType.DXT3;
                    break;
                case D3DFormat.DXT5:
                    TextureType = TextureType.DXT5;
                    break;
                case D3DFormat.A8R8G8B8:
                    TextureType = TextureType.A8R8G8B8;
                    break;
                case D3DFormat.L8:
                    TextureType = TextureType.L8;
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }

            Levels = info.Levels;
            Info = info;
        }

        internal TextureInfo Info { get; set; }

        public uint Width { get; private set; }
        public uint Height { get; private set; }
        public TextureType TextureType { get; private set; }
        public byte[] TextureData => Info.TextureData;
        internal int TextureDataOffset => Info.TextureDataOffset;
        internal int TextureDataLength => Info.TextureDataLength;
        public string Name { get; private set; }
        public int Levels { get; private set; }

        public string TitleName
        {
            get
            {
                string name = Name;
                if (name.StartsWith("pack:/"))
                {
                    name = Name.Substring(6);
                }
                if (name.EndsWith(".dds"))
                {
                    name = name.Substring(0, name.Length - 4);
                }
                return name;
            }
        }

        public RageUnityTexture DecodeAsThumbnail()
        {
            if (_thumbnailCache == null)
            {
                RageUnityTexture image = Decode();

                int thumbWidth = ThumbnailSize;
                int thumbHeight = ThumbnailSize;
                if (Width > Height)
                {
                    thumbHeight = (int)Math.Ceiling(((float)Height / Width) * ThumbnailSize);
                }
                else if (Height > Width)
                {
                    thumbWidth = (int)Math.Ceiling(((float)Width / Height) * ThumbnailSize);
                }

                _thumbnailCache = image;
            }

            return _thumbnailCache;
        }

        public RageUnityTexture Decode()
        {
            return Decode(0);
        }

        internal RageUnityTexture DecodeForModel(ModelTextureUsage usage = ModelTextureUsage.Color)
        {
            // Many TXDs repeat names at different resolutions. Share GPU uploads only
            // after the model resolved its own dictionary and the mip data matches.
            lock (modelTextures)
            {
                ref RageUnityTexture result = ref _modelTexture;
                if (usage == ModelTextureUsage.Normal) result = ref _modelNormal;
                if (usage == ModelTextureUsage.Mask) result = ref _modelMask;
                if (result != null) return result;
                var hash = Hash128.Compute(TextureData, TextureDataOffset, TextureDataLength);
                var key = (hash, Width, Height, TextureType, Levels, usage);
                if (!modelTextures.TryGetValue(key, out result))
                {
                    result = Decode();
                    result.usage = usage;
                    modelTextures.Add(key, result);
                }
                return result;
            }
        }

        // An offline world bake visits every dictionary, in bounded batches.
        public static void ClearSharedModelTextures()
        {
            lock (modelTextures) modelTextures.Clear();
        }

        public RageUnityTexture Decode(int level)
        {
            return TextureDecoder.Decode(this, level);
        }

        public void Encode(Texture2D image)
        {
            for (int i = 0; i < Levels; i++)
            {
                TextureEncoder.Encode(this, image, i);
            }

            if (_thumbnailCache != null)
            {
                //UnityEngine.Object.Destroy(_thumbnailCache);
                _thumbnailCache = null;
            }
        }

        public override string ToString()
        {
            return string.Format("{0} ({1}x{2} {3})", Name, Width, Height, TextureType);
        }

        public uint GetTextureDataSize(int level)
        {
            return TextureInfo.GetMipDataSize(GetWidth(level), GetHeight(level), Info.Format);
        }

        public uint GetWidth(int level)
        {
            return Math.Max(1u, Width >> level);
        }

        public uint GetHeight(int level)
        {
            return Math.Max(1u, Height >> level);
        }

        private void GetMipRange(int level, out int offset, out int size)
        {
            if (level < 0 || level >= Math.Max(Levels, 1) || level >= 32)
                throw new ArgumentOutOfRangeException(nameof(level));
            long relative = 0;
            for (int i = 0; i < level; i++)
                relative += GetTextureDataSize(i);
            size = checked((int)GetTextureDataSize(level));
            long available = Math.Min(TextureDataLength, TextureData.LongLength - TextureDataOffset);
            if (TextureDataOffset < 0 || size == 0 || relative + size > available)
                throw new System.IO.InvalidDataException($"Incomplete mip {level} in texture '{Name}'.");
            offset = checked(TextureDataOffset + (int)relative);
        }

        public byte[] GetTextureData(int level)
        {
            GetMipRange(level, out int offset, out int size);

            if (level == 0 && TextureDataOffset == 0 && size == TextureData.Length)
                return TextureData;

            var data = new byte[size];
            Buffer.BlockCopy(TextureData, offset, data, 0, size);
            return data;
        }

        internal ReadOnlySpan<byte> GetMipSpan(int level)
        {
            GetMipRange(level, out int offset, out int size);
            return new ReadOnlySpan<byte>(TextureData, offset, size);
        }

        public unsafe NativeArray<byte> GetTextureDataNative(int level, Allocator allocator)
        {
            GetMipRange(level, out int offset, out int size);

            var native = new NativeArray<byte>(size, allocator, NativeArrayOptions.UninitializedMemory);
            fixed (byte* src = &TextureData[offset])
            {
                UnsafeUtility.MemCpy(native.GetUnsafePtr(), src, size);
            }
            return native;
        }

        public void SetTextureData(int level, byte[] data)
        {
            GetMipRange(level, out int offset, out int size);
            Buffer.BlockCopy(data, 0, TextureData, offset, size);
            _modelTexture = _modelNormal = _modelMask = null;
        }

        #region Implementation of IDisposable

        public void Dispose()
        {
            Info = null;
            _modelTexture = _modelNormal = _modelMask = null;

            if (_thumbnailCache != null)
            {
                //UnityEngine.Object.Destroy(_thumbnailCache);
                _thumbnailCache = null;
            }
        }

        #endregion
    }
}
