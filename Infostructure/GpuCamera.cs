using System.Numerics;
using System.Runtime.InteropServices;

namespace RayTracing2._0.Infostructure;

// Разметка должна побайтово совпадать с uniform CameraData в shaders/shader.comp (std140):
// mat4 — 64 байта, vec4 — 16 байт, дальше скаляры по 4 байта (vec3 занимает свой 16-байтный
// слот, SamplesPerAxis сидит в его хвосте).
//
// Matrix4x4 в System.Numerics хранится по строкам, а GLSL читает mat4 по столбцам, так что
// в шейдере матрица оказывается транспонированной и `rotation * vec4(dir, 0)` даёт ровно
// Vector3.Transform(dir, rotation) из C#.
[StructLayout(LayoutKind.Sequential, Pack = 4, Size = 144)]
public struct GpuCamera
{
    public Matrix4x4 Rotation;
    public Vector4 Position;
    public int SphereCount;
    public int TriangleCount;
    public int LightCount;
    // Подсветка рёбер (wireframe): 0 — выключена, иначе ширина кромки как доля высоты
    // треугольника. Зеркалит MeshObject.ShowEdges/EdgeWidth/EdgeColor из CPU-рендера.
    public float EdgeWidth;
    public Vector3 EdgeColor;
    public int SamplesPerAxis;
    // Зеркалят GlobalLightningParameters: 0 выключает AO, радиус — дальность окклюдеров.
    public int AmbientOcclusionSamples;
    public float AmbientOcclusionRadius;
    // Лучей на источник с Radius > 0 (мягкие тени); 0 радиуса — один луч.
    public int ShadowSamples;
    // Накопление: сколько кадров уже лежит в accumulation-буфере (0 — камера двигалась,
    // буфер перезаписывается) и монотонный номер кадра как сид для RNG.
    public int AccumulatedCount;
    public int FrameSeed;
    // Зеркалят GlobalLightningParameters: экспозиция перед тон-кривой и сила фонового
    // (рассеянного) света. Живые ручки — меняются без перевыгрузки сцены.
    public float Exposure;
    public float AmbientIntensity;
}
