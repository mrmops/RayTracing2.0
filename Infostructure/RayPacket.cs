using System;
using System.Numerics;

namespace RayTracing2._0.Infostructure
{
    public struct RayPacket
    {
        public Vector<float> OriginX;
        public Vector<float> OriginY;
        public Vector<float> OriginZ;

        public Vector<float> DirX;
        public Vector<float> DirY;
        public Vector<float> DirZ;

        public Vector<float> InvDirX;
        public Vector<float> InvDirY;
        public Vector<float> InvDirZ;

        public Vector<float> DirectionDot;

        // Building a packet used to run six LINQ Select().ToArray() chains over a List of
        // tuples: a list, six arrays and six iterators for every eight rays, which is more
        // allocation per ray than the scalar path does in total. A packet exists to save work,
        // so it cannot afford to hand back more than the SIMD win. The lanes come in as a span
        // and go out through one stack buffer that is refilled six times.
        public RayPacket(ReadOnlySpan<(Vector3 Origin, Vector3 Direction)> rays)
        {
            var width = Vector<float>.Count;

            if (rays.Length != width)
            {
                throw new ArgumentException("Number of rays must match vector width", nameof(rays));
            }

            Span<float> lane = stackalloc float[width];

            for (var i = 0; i < width; i++) lane[i] = rays[i].Origin.X;
            OriginX = new Vector<float>(lane);
            for (var i = 0; i < width; i++) lane[i] = rays[i].Origin.Y;
            OriginY = new Vector<float>(lane);
            for (var i = 0; i < width; i++) lane[i] = rays[i].Origin.Z;
            OriginZ = new Vector<float>(lane);

            for (var i = 0; i < width; i++) lane[i] = rays[i].Direction.X;
            DirX = new Vector<float>(lane);
            for (var i = 0; i < width; i++) lane[i] = rays[i].Direction.Y;
            DirY = new Vector<float>(lane);
            for (var i = 0; i < width; i++) lane[i] = rays[i].Direction.Z;
            DirZ = new Vector<float>(lane);

            DirectionDot = DirX * DirX + DirY * DirY + DirZ * DirZ;

            InvDirX = Vector<float>.One / DirX;
            InvDirY = Vector<float>.One / DirY;
            InvDirZ = Vector<float>.One / DirZ;
        }

        // Pulls one lane back out as a scalar ray. Shading is still one ray at a time, and so
        // are the scene objects that have no packet path of their own, so every packet ends up
        // being unpacked again somewhere.
        public Ray GetRay(int lane) => new(
            new Vector3(OriginX[lane], OriginY[lane], OriginZ[lane]),
            new Vector3(DirX[lane], DirY[lane], DirZ[lane])
        );
    }
}
