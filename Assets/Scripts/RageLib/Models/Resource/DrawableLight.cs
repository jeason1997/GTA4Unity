using System.IO;
using UnityEngine;

namespace RageLib.Models.Resource
{
    public readonly struct DrawableLight
    {
        // GTA IV's 32-bit CLightAttr includes its four-byte datBase header.
        internal const int RecordSize = 108;
        public readonly Vector3 Position;
        public readonly Vector3 Direction;
        public readonly Color32 Color;
        public readonly float Range;
        public readonly float Intensity;
        public readonly float CoronaSize;
        public readonly float InnerAngle;
        public readonly float OuterAngle;
        public readonly uint Flags;
        public readonly byte Type;
        public readonly float CoronaBrightness;
        public readonly float FadeDistance;
        public readonly int BoneTag;

        public DrawableLight(Vector3 position, Vector3 direction, Color32 color, float range,
            float intensity, float coronaSize, float innerAngle, float outerAngle, uint flags,
            byte type, float coronaBrightness, float fadeDistance, int boneTag = -1)
        {
            Position = position;
            Direction = direction;
            Color = color;
            Range = range;
            Intensity = intensity;
            CoronaSize = coronaSize;
            InnerAngle = innerAngle;
            OuterAngle = outerAngle;
            Flags = flags;
            Type = type;
            CoronaBrightness = coronaBrightness;
            FadeDistance = fadeDistance;
            BoneTag = boneTag;
        }

        internal DrawableLight(BinaryReader reader)
        {
            long start = reader.BaseStream.Position;
            reader.BaseStream.Position += 4;
            Position = ReadVector(reader);
            Direction = ReadVector(reader);
            reader.BaseStream.Position += 12; // Tangent.
            Color = new Color32(reader.ReadByte(), reader.ReadByte(), reader.ReadByte(), 255);
            reader.BaseStream.Position += 13; // Stored alpha and LOD/volume fields.
            Range = reader.ReadSingle();
            Intensity = reader.ReadSingle();
            CoronaSize = reader.ReadSingle();
            InnerAngle = reader.ReadSingle();
            OuterAngle = reader.ReadSingle();
            Flags = reader.ReadUInt32();
            reader.BaseStream.Position += 11; // Texture hashes, flashiness and padding.
            Type = reader.ReadByte();
            CoronaBrightness = reader.ReadSingle();
            FadeDistance = reader.ReadSingle();
            BoneTag = -1;
            reader.BaseStream.Position = start + RecordSize;
        }

        private static Vector3 ReadVector(BinaryReader reader) =>
            new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
    }
}
