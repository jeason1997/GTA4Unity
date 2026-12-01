using System;
using System.IO;
using System.IO.Compression;
using RageLib.Common.Resources;

namespace RageLib.Collision
{
    // Parses .wbn (world bound) RSC5 resource files.
    // Root is pgDictionary<phBound>, actual bound ptr at +0x08.
    public class CollisionFile
    {
        public PhBoundGeometry[] Geometries { get; private set; }
        public PhBound[] Primitives { get; private set; }
        public int RootBoundType { get; private set; }

        public void Open(string filename)
        {
            using var stream = System.IO.File.OpenRead(filename);
            Open(stream);
        }

        public void Open(Stream stream)
        {
            var res = new ResourceFile();
            res.Read(stream);

            if (res.Type != ResourceType.Bounds)
                throw new Exception("Not a bounds resource file");

            Parse(res.SystemMemData);
        }

        // The root phBound stores a world-space AABB. Reading just this header avoids
        // allocating every vertex and polygon while indexing an existing map pack.
        public static UnityEngine.Bounds ReadWorldBounds(Stream stream, byte[] scratch)
        {
            var header = new ResourceHeader();
            header.Read(new BinaryReader(stream));
            if (header.Magic != ResourceHeader.MagicValue || header.Type != ResourceType.Bounds)
                throw new InvalidDataException("Invalid collision resource.");
            if (header.CompressCodec == CompressionType.Deflate)
            {
                using var input = new DeflateStream(stream, CompressionMode.Decompress, true);
                using var reader = new BinaryReader(input);
                reader.ReadUInt64();
                int offset = (int)(reader.ReadUInt32() & 0x0fffffff);
                if (offset < 12 || offset > header.GetSystemMemSize() - 48)
                    throw new InvalidDataException("Invalid collision bound offset.");
                for (int left = offset + 16 - 12; left > 0;)
                {
                    int read = input.Read(scratch, 0, Math.Min(scratch.Length, left));
                    if (read == 0) throw new EndOfStreamException();
                    left -= read;
                }
                return ReadBounds(reader);
            }
            stream.Position = 0;
            using var resource = new ResourceFile();
            resource.Read(stream);
            using var data = new MemoryStream(resource.SystemMemData);
            using var boundsReader = new BinaryReader(data);
            data.Position = 8;
            data.Position = (boundsReader.ReadUInt32() & 0x0fffffff) + 16;
            return ReadBounds(boundsReader);
        }

        private static UnityEngine.Bounds ReadBounds(BinaryReader reader)
        {
            float maxX = reader.ReadSingle(), maxY = reader.ReadSingle(), maxZ = reader.ReadSingle();
            reader.ReadSingle();
            float minX = reader.ReadSingle(), minY = reader.ReadSingle(), minZ = reader.ReadSingle();
            var bounds = new UnityEngine.Bounds();
            bounds.SetMinMax(new UnityEngine.Vector3(-maxX, minZ, -maxY), new UnityEngine.Vector3(-minX, maxZ, -minY));
            return bounds;
        }

        private void Parse(byte[] data)
        {
            // Root pgDictionary: bound ptr at +0x08
            uint rootPtrRaw = BitConverter.ToUInt32(data, 8);
            uint boundOffset = rootPtrRaw & 0x0FFFFFFF;
            if (boundOffset + 0x80 > data.Length)
                throw new Exception($"Root bound offset {boundOffset:#x} out of range");

            byte boundType = data[boundOffset + 4];
            RootBoundType = boundType;

            if (boundType == (byte)BoundType.BVH || boundType == (byte)BoundType.Geometry ||
                boundType == (byte)BoundType.Box)
            {
                var geom = ReadGeometry(data, boundOffset);
                Geometries = new[] { geom };
                Primitives = Array.Empty<PhBound>();
            }
            else if (boundType == (byte)BoundType.Sphere || boundType == (byte)BoundType.Capsule)
            {
                Geometries = Array.Empty<PhBoundGeometry>();
                Primitives = new[] { ReadPrimitive(data, boundOffset) };
            }
            else if (boundType == (byte)BoundType.Composite)
            {
                using var ms = new MemoryStream(data);
                ms.Seek(boundOffset, SeekOrigin.Begin);
                using var br = new BinaryReader(ms);

                var composite = new PhBoundComposite();
                composite.Read(br);
                composite.ReadComposite(data, boundOffset);
                Geometries = composite.Children;
                Primitives = composite.Primitives;
            }
            else
            {
                Geometries = Array.Empty<PhBoundGeometry>();
                Primitives = Array.Empty<PhBound>();
            }
        }

        private static PhBound ReadPrimitive(byte[] data, uint offset)
        {
            using var ms = new MemoryStream(data);
            ms.Seek(offset, SeekOrigin.Begin);
            using var br = new BinaryReader(ms);

            var bound = new PhBound();
            bound.Read(br);
            return bound;
        }

        private static PhBoundGeometry ReadGeometry(byte[] data, uint offset)
        {
            using var ms = new MemoryStream(data);
            ms.Seek(offset, SeekOrigin.Begin);
            using var br = new BinaryReader(ms);

            var geom = new PhBoundGeometry();
            geom.Read(br);
            geom.ReadGeometry(br, data);
            return geom;
        }

        public int TotalVertices
        {
            get
            {
                int total = 0;
                if (Geometries != null)
                    foreach (var g in Geometries)
                        total += g.NumVertices;
                return total;
            }
        }

        public int TotalTriangles
        {
            get
            {
                int total = 0;
                if (Geometries != null)
                    foreach (var g in Geometries)
                        total += g.NumPolygons;
                return total;
            }
        }
    }
}
