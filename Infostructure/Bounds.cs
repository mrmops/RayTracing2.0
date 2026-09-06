using Assimp;
using RayTracing2._0.Infostructure;
using System;
using System.Numerics;

namespace RayTracing2._0.Infostructure
{
    public struct Bounds
    {
        public Vector3 Min;
        public Vector3 Max;

        public Bounds(Vector3 min, Vector3 max)
        {
            Min = min;
            Max = max;
        }

        public static Bounds FromSphere(Vector3 center, float radius)
        {
            var r = new Vector3(radius);
            return new Bounds(center - r, center + r);
        }

        public static Bounds Union(Bounds a, Bounds b)
        {
            return new Bounds(Vector3.Min(a.Min, b.Min), Vector3.Max(a.Max, b.Max));
        }

        // Slab method intersection. Returns true if ray intersects box between tMin and tMax
        public bool Intersect(Ray ray, float tMin, float tMax)
        {
            var invDirX = 1f / ray.Direction.X;
            var t0x = (Min.X - ray.StartPoint.X) * invDirX;
            var t1x = (Max.X - ray.StartPoint.X) * invDirX;
            if (invDirX < 0) { var tmp = t0x; t0x = t1x; t1x = tmp; }
            tMin = MathF.Max(tMin, t0x);
            tMax = MathF.Min(tMax, t1x);
            if (tMax <= tMin) return false;

            var invDirY = 1f / ray.Direction.Y;
            var t0y = (Min.Y - ray.StartPoint.Y) * invDirY;
            var t1y = (Max.Y - ray.StartPoint.Y) * invDirY;
            if (invDirY < 0) { var tmp = t0y; t0y = t1y; t1y = tmp; }
            tMin = MathF.Max(tMin, t0y);
            tMax = MathF.Min(tMax, t1y);
            if (tMax <= tMin) return false;

            var invDirZ = 1f / ray.Direction.Z;
            var t0z = (Min.Z - ray.StartPoint.Z) * invDirZ;
            var t1z = (Max.Z - ray.StartPoint.Z) * invDirZ;
            if (invDirZ < 0) { var tmp = t0z; t0z = t1z; t1z = tmp; }
            tMin = MathF.Max(tMin, t0z);
            tMax = MathF.Min(tMax, t1z);
            if (tMax <= tMin) return false;

            return true;
        }

        // The slab test for a whole packet: gives back the lane mask of rays whose remaining
        // [tMin, tMax] interval still overlaps the box. A mask, not a bool, because the lanes
        // disagree - the caller drops the node only once the mask comes back empty, since one
        // lane still wanting the node is enough to make the whole packet descend into it.
        //
        // The scalar version swaps the near and far plane when a direction component is
        // negative. That branch cannot be taken per lane, so this takes the min and the max of
        // the pair instead: same answer, no branch, and the +-Infinity that a zero direction
        // component produces orders correctly on its own.
        internal Vector<int> IntersectPacket(in RayPacket rays, Vector<float> tMin, Vector<float> tMax)
        {
            var t0x = (new Vector<float>(Min.X) - rays.OriginX) * rays.InvDirX;
            var t1x = (new Vector<float>(Max.X) - rays.OriginX) * rays.InvDirX;
            tMin = Vector.Max(tMin, Vector.Min(t0x, t1x));
            tMax = Vector.Min(tMax, Vector.Max(t0x, t1x));

            var t0y = (new Vector<float>(Min.Y) - rays.OriginY) * rays.InvDirY;
            var t1y = (new Vector<float>(Max.Y) - rays.OriginY) * rays.InvDirY;
            tMin = Vector.Max(tMin, Vector.Min(t0y, t1y));
            tMax = Vector.Min(tMax, Vector.Max(t0y, t1y));

            var t0z = (new Vector<float>(Min.Z) - rays.OriginZ) * rays.InvDirZ;
            var t1z = (new Vector<float>(Max.Z) - rays.OriginZ) * rays.InvDirZ;
            tMin = Vector.Max(tMin, Vector.Min(t0z, t1z));
            tMax = Vector.Min(tMax, Vector.Max(t0z, t1z));

            return Vector.GreaterThan(tMax, tMin);
        }
    }
}
