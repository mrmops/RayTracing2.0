using System.Numerics;
using System.Runtime.InteropServices;

namespace RayTracing2._0.Infostructure;

// Разметка должна побайтово совпадать с struct GpuSphere в shaders/shader.comp (std430):
// в GLSL vec3 выравнивается по 16 байт, поэтому после каждого Vector3 идёт float,
// добивающий слот. Итого 48 байт, stride массива кратен 16.
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct GpuSphere
{
    public Vector3 Center;
    public float Radius;
    public Vector3 Color;
    public float Reflect;
    public float Specular;
    public float Refractive;
    public float Absorption;
    private float _padding;
}
