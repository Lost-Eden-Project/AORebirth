namespace AORebirth.World.Collision
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Numerics;

    /// <summary>
    /// Decodes the collision an org city house template carries (RDB 1000040, everything after its advantages:
    /// City.dll <c>CityHouseTemplate_c::GrabKDTreeBlob</c> 1000e5f5). The client builds a <c>KDTreeSurface_c</c> from it
    /// (10021df0 over the blob, 100216c5 the reader) and hangs it in the playfield as the house's surface
    /// (<c>PlayfieldCityHolderClient_c::MakeHouseSurfaceAtTilePos</c> 100168e7), so this is what a player stands on.
    /// <para>
    /// The blob is range coded (decoder 10022132 / 10021f96). It holds a version, the mesh and tree node counts, a
    /// shared bounding box in 0.01 m units, then each mesh as a connectivity-coded triangle mesh (100228de) whose
    /// vertices are positions in that grid, and after the meshes the tree, which this leaves out: its first symbol is
    /// the marker 0x5a (90), checked here so a mis-decode fails instead of producing wrong geometry. Vertices come out
    /// house-local (metres from the layout's corner, rotation 0), as the doors are.
    /// </para>
    /// </summary>
    public static class HouseCollisionBlob
    {
        /// <summary>The grid the client decodes into (100216c5 stores it and hands it to the mesh reader).</summary>
        public const float Scale = 0.01f;

        const int TreeMarker = 0x5a;
        const int MaxVertices = ushort.MaxValue;
        const int MaxTriangles = 4 * ushort.MaxValue;
        const int MaxMeshes = 4096;

        /// <summary>Decodes <paramref name="blob"/>; false with the reason when it is not a house collision blob.</summary>
        public static bool TryDecode(byte[]? blob, out IReadOnlyList<CollisionTriangleMesh> meshes, out string? error)
        {
            meshes = Array.Empty<CollisionTriangleMesh>();
            error = null;
            if (blob == null || blob.Length == 0)
                return true;

            try
            {
                meshes = Decode(blob);
                return true;
            }
            catch (InvalidDataException exception)
            {
                error = exception.Message;
                return false;
            }
        }

        /// <summary>Decodes <paramref name="blob"/> or throws <see cref="InvalidDataException"/>.</summary>
        public static IReadOnlyList<CollisionTriangleMesh> Decode(byte[] blob)
        {
            ArgumentNullException.ThrowIfNull(blob);
            var decoder = new RangeDecoder(blob);
            decoder.Uniform(15); // format version, unused by the client
            int meshCount = ReadCount(decoder);
            if (meshCount == 0)
                return Array.Empty<CollisionTriangleMesh>();
            if (meshCount > MaxMeshes)
                throw new InvalidDataException("House collision claims " + meshCount + " meshes.");
            ReadCount(decoder); // tree nodes, read after the meshes

            var box = new int[6];
            for (int i = 0; i < box.Length; i++)
                box[i] = unchecked((int)decoder.Uniform(0x1000000) - 0x800000);

            var meshes = new List<CollisionTriangleMesh>(meshCount);
            for (int i = 0; i < meshCount; i++)
            {
                CollisionTriangleMesh? mesh = DecodeMesh(decoder, box);
                if (mesh != null)
                    meshes.Add(mesh);
            }

            if (decoder.Uniform(0xff) != TreeMarker)
                throw new InvalidDataException("House collision does not reach its tree marker after " + meshCount + " meshes.");
            return meshes;
        }

        /// <summary>100216c5: a count below 100 straight, else 100 plus up to a million.</summary>
        static int ReadCount(RangeDecoder decoder)
            => decoder.Bit(1, 1) ? (int)decoder.Uniform(1000000) + 100 : (int)decoder.Uniform(100);

        sealed class Edge
        {
            public int A;
            public int B;

            public Edge(int a, int b)
            {
                A = a;
                B = b;
            }
        }

        /// <summary>
        /// 100228de: one mesh. Its own box inside the shared one (10025652), then components: a first triangle of three
        /// new vertices, and an edge queue that grows triangles off each edge in turn. An edge either closes onto a
        /// neighbouring edge, fans onto one, or takes a vertex (new, or one already decoded); in a mesh flagged as having
        /// borders an edge may also be one. A mesh the encoder marked empty decodes to nothing.
        /// </summary>
        static CollisionTriangleMesh? DecodeMesh(RangeDecoder decoder, int[] box)
        {
            var min = new int[3];
            var extent = new int[3];
            for (int k = 0; k < 3; k++)
                min[k] = unchecked((int)decoder.Uniform(Span(box[k + 3], box[k])) + box[k]);
            for (int k = 0; k < 3; k++)
                extent[k] = unchecked((int)decoder.Uniform(Span(box[k + 3], min[k])) + 1);

            var vertices = new List<(int X, int Y, int Z)>();
            var triangles = new List<CollisionTriangle>();
            var edges = new LinkedList<Edge>();

            int NewVertex()
            {
                if (vertices.Count >= MaxVertices)
                    throw new InvalidDataException("House collision mesh has more vertices than its indices hold.");
                Span<int> position = stackalloc int[3];
                for (int k = 0; k < 3; k++)
                {
                    int offset;
                    if (!decoder.Bit(0x44, 0x11))
                    {
                        if (extent[k] <= 2)
                            throw new InvalidDataException("House collision vertex inside a box too thin to hold one.");
                        offset = (int)decoder.Uniform((uint)(extent[k] - 2)) + 1;
                    }
                    else
                    {
                        offset = decoder.Bit(3, 3) ? 0 : extent[k] - 1;
                    }

                    position[k] = min[k] + offset;
                }

                vertices.Add((position[0], position[1], position[2]));
                return vertices.Count - 1;
            }

            // 10025e9f: how the third vertex sits against an edge pair, as the odds of joining them.
            int Bend(Edge? first, Edge? second)
            {
                if (first == null || second == null)
                    return 0;
                (int X, int Y, int Z) o = vertices[first.B];
                (int X, int Y, int Z) u = vertices[first.A];
                (int X, int Y, int Z) w = vertices[second.B];
                int dot = unchecked(((w.Y - o.Y) * (u.Y - o.Y)) + ((w.X - o.X) * (u.X - o.X)) + ((w.Z - o.Z) * (u.Z - o.Z)));
                return dot == 0 ? 0x61 : dot > 0 ? 0xa7 : 0x31;
            }

            Edge? FindEndingAt(int vertex)
            {
                for (LinkedListNode<Edge>? node = edges.First; node != null; node = node.Next)
                    if (node.Value.B == vertex)
                        return node.Value;
                return null;
            }

            Edge? FindStartingAt(int vertex)
            {
                for (LinkedListNode<Edge>? node = edges.First; node != null; node = node.Next)
                    if (node.Value.A == vertex)
                        return node.Value;
                return null;
            }

            bool hasBorders = decoder.Bit(3, 2);
            do
            {
                int a = NewVertex(), b = NewVertex(), c = NewVertex();
                triangles.Add(new CollisionTriangle(a, b, c));
                edges.AddLast(new Edge(a, b));
                edges.AddLast(new Edge(b, c));
                edges.AddLast(new Edge(c, a));

                while (edges.First is { } head)
                {
                    // Corrupt data can fan off already-decoded vertices forever; a house is a few thousand triangles.
                    if (triangles.Count > MaxTriangles)
                        throw new InvalidDataException("House collision mesh runs past " + MaxTriangles + " triangles.");
                    Edge current = head.Value;
                    edges.RemoveFirst();
                    if (hasBorders && !decoder.Bit(2, 6))
                        continue;

                    Edge? before = FindEndingAt(current.A);
                    Edge? after = FindStartingAt(current.B);
                    if (before != null || after != null)
                    {
                        int bendBefore = Bend(before, current);
                        int bendAfter = Bend(current, after);
                        if (decoder.Bit(200, (uint)(bendAfter + bendBefore)))
                        {
                            if (before != null && after != null && before.A == after.B)
                            {
                                // The hole left is this triangle: it closes, taking both neighbours with it.
                                triangles.Add(new CollisionTriangle(before.B, before.A, current.B));
                                edges.Remove(before);
                                edges.Remove(after);
                            }
                            else if (!decoder.Bit((uint)bendAfter, (uint)bendBefore))
                            {
                                triangles.Add(new CollisionTriangle(current.B, current.A, after!.B));
                                after.A = current.A;
                            }
                            else
                            {
                                triangles.Add(new CollisionTriangle(before!.B, before.A, current.B));
                                before.B = current.B;
                            }

                            continue;
                        }
                    }

                    // 1002641b: a vertex off this edge, one already decoded one time in sixteen.
                    int vertex = !decoder.Bit(1, 15) ? (int)decoder.Uniform((uint)vertices.Count) : NewVertex();
                    triangles.Add(new CollisionTriangle(vertex, current.B, current.A));
                    edges.AddLast(new Edge(current.A, vertex));
                    edges.AddLast(new Edge(vertex, current.B));
                }
            }
            while (decoder.Bit(0x18, 1));

            if (!decoder.Bit(1, 999))
                return null;

            // 10026251: each grid point's centre.
            var points = new Vector3[vertices.Count];
            for (int i = 0; i < points.Length; i++)
            {
                (int x, int y, int z) = vertices[i];
                points[i] = new Vector3((x + 0.5f) * Scale, (y + 0.5f) * Scale, (z + 0.5f) * Scale);
            }

            return new CollisionTriangleMesh(points, triangles.ToArray(), cellId: null, source: "house");
        }

        static uint Span(int max, int min)
        {
            long span = (long)max - min + 1;
            if (span <= 0 || span > uint.MaxValue)
                throw new InvalidDataException("House collision box is inverted.");
            return (uint)span;
        }

        /// <summary>The client's range decoder: 32-bit range and code, bytes shifted in while the range is under 2^24.</summary>
        sealed class RangeDecoder
        {
            readonly byte[] _data;
            int _position;
            uint _range = 1;
            uint _code;

            public RangeDecoder(byte[] data) => _data = data;

            void Normalize()
            {
                while (_range < 0x1000000)
                {
                    _range <<= 8;
                    _code <<= 8;
                    if (_position < _data.Length)
                        _code |= _data[_position++];
                }
            }

            /// <summary>10022132: a value in [0, <paramref name="count"/>).</summary>
            public uint Uniform(uint count)
            {
                if (count == 0)
                    throw new InvalidDataException("House collision asks for a value out of nothing.");
                Normalize();
                uint value = (uint)((ulong)_code * count / _range);
                uint high = (uint)((ulong)unchecked(value + 1) * _range / count);
                if (high <= _code)
                {
                    high = (uint)((ulong)unchecked(value + 2) * _range / count);
                    value = unchecked(value + 1);
                }

                uint low = (uint)((ulong)value * _range / count);
                _code = unchecked(_code - low);
                _range = unchecked(high - low);
                return value;
            }

            /// <summary>10021f96: false with odds <paramref name="zero"/>, true with odds <paramref name="one"/>.</summary>
            public bool Bit(uint zero, uint one)
            {
                uint total = unchecked(zero + one);
                if (total == 0)
                    throw new InvalidDataException("House collision asks for a bit with no odds.");
                Normalize();
                uint split = (uint)((ulong)zero * _range / total);
                if (_code < split)
                {
                    _range = split;
                    return false;
                }

                _range = unchecked(_range - split);
                _code = unchecked(_code - split);
                return true;
            }
        }
    }
}
