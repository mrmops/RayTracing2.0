using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;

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

        public Vector<float> DirectionDot;

        public RayPacket(List<(Vector3 Origin, Vector3 Direction)> rays)
        {
            if(rays.Count != Vector<float>.Count)
            {
                throw new ArgumentException("Number of rays must match vector width");
            }

            OriginX = new Vector<float>(rays.Select(r => r.Origin.X).ToArray());
            OriginY = new Vector<float>(rays.Select(r => r.Origin.Y).ToArray());
            OriginZ = new Vector<float>(rays.Select(r => r.Origin.Z).ToArray());
            DirX = new Vector<float>(rays.Select(r => r.Direction.X).ToArray());
            DirY = new Vector<float>(rays.Select(r => r.Direction.Y).ToArray());
            DirZ = new Vector<float>(rays.Select(r => r.Direction.Z).ToArray());

            DirectionDot = DirX * DirX + DirY * DirY + DirZ * DirZ;
        }
    }
}
