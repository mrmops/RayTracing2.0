using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;

namespace RayTracing2._0.Infostructure;

// Разметка должна побайтово совпадать с struct GpuMaterial в shaders/shader.comp (std430):
// vec3 выравнивается по 16 байт, поэтому за Color сразу идёт Reflect, добивая слот.
// Индексы текстур ссылаются на массив sampler2D в шейдере; -1 — текстуры нет,
// используется плоское значение из полей выше.
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct GpuMaterial
{
    public Vector3 Color;
    public float Reflect;
    public float Specular;
    public float Refractive;
    public float Absorption;
    // Порог alpha-теста в шейдере (волосы, ресницы); -1 — тест выключен.
    public float AlphaCutoff;
    public int ColorTexture;
    public int NormalTexture;
    public int ParamsTexture;
    // 1 — alphaMode BLEND (дробная прозрачность), 0 — бинарный cutout.
    public float Blend;
}

// Разметка должна побайтово совпадать с struct GpuTriangle в shaders/shader.comp (std430).
// Позиции, нормали и UV всех трёх вершин — плоско, без индексного буфера: так шейдер
// треугольник читает одним обращением, ценой ~110 МБ на миллион треугольников.
// Текстурные координаты разложены по float-слотам после позиций и нормалей.
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct GpuTriangle
{
    public Vector3 V0;
    public float TU0;
    public Vector3 V1;
    public float TU1;
    public Vector3 V2;
    public float TU2;
    public Vector3 N0;
    public float TV0;
    public Vector3 N1;
    public float TV1;
    public Vector3 N2;
    public float TV2;
    public int MaterialIndex;
    private float _p6;
    private float _p7;
    private float _p8;
}

// Разметка должна побайтово совпадать с struct GpuLight в shaders/shader.comp (std430).
// Type: 0 — точечный (PositionOrDirection — позиция, затухание 1/d²),
//       1 — направленный (PositionOrDirection — направление К источнику).
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct GpuLight
{
    public Vector3 PositionOrDirection;
    public int Type;
    public Vector3 Color;
    public float Intensity;
    public float Radius;
    private float _p0;
    private float _p1;
    private float _p2;
}

// Сырые пиксели текстуры для выгрузки на GPU. Srgb=true только для карты цвета:
// такие картинки создаются с форматом R8G8B8A8_SRGB, и сэмплирование само декодирует
// в линейное пространство — как CPU-версия делает вручную через SrgbToLinear.
public class GpuTexture
{
    public int Width;
    public int Height;
    public byte[] Pixels = Array.Empty<byte>();
    public bool Srgb;
}

// Разметка должна побайтово совпадать с struct GpuBvhNode в shaders/shader.comp (std430).
// Внутренний узел: ChildA/ChildB — индексы дочерних узлов.
// Лист: ChildA — индекс первого треугольника, ChildB = -(количество) - 1 (отрицательный —
// признак листа). Треугольники листа лежат в массиве непрерывно — билдер их переупорядочивает.
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct GpuBvhNode
{
    public Vector3 BoundsMin;
    public int ChildA;
    public Vector3 BoundsMax;
    public int ChildB;
}

// Вся геометрия сцены, готовая к выгрузке на GPU.
public class GpuSceneData
{
    public GpuSphere[] Spheres = Array.Empty<GpuSphere>();
    public GpuMaterial[] Materials = Array.Empty<GpuMaterial>();
    public GpuTriangle[] Triangles = Array.Empty<GpuTriangle>();
    public GpuBvhNode[] BvhNodes = Array.Empty<GpuBvhNode>();
    public GpuTexture[] Textures = Array.Empty<GpuTexture>();
    public GpuLight[] Lights = Array.Empty<GpuLight>();
}

// Строит плоский BVH поверх массива треугольников. Разбиение — медианное по самой длинной
// оси центроидов, как и в CPU-BVH сцены. Треугольники переупорядочиваются на месте, чтобы
// каждый лист ссылался на непрерывный диапазон — отдельный индексный массив не нужен.
public static class GpuBvhBuilder
{
    private const int LeafSize = 8;

    public static GpuBvhNode[] Build(GpuTriangle[] triangles)
    {
        if (triangles.Length == 0) return Array.Empty<GpuBvhNode>();

        var centroids = new Vector3[triangles.Length];
        for (int i = 0; i < triangles.Length; i++)
        {
            var t = triangles[i];
            centroids[i] = (t.V0 + t.V1 + t.V2) / 3f;
        }

        var indices = new int[triangles.Length];
        for (int i = 0; i < indices.Length; i++) indices[i] = i;

        var nodes = new List<GpuBvhNode>(triangles.Length / LeafSize * 2);
        var ordered = new GpuTriangle[triangles.Length];
        var nextTriangle = 0;

        int BuildNode(int start, int count)
        {
            var nodeIndex = nodes.Count;
            nodes.Add(default);

            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            for (int i = start; i < start + count; i++)
            {
                var t = triangles[indices[i]];
                min = Vector3.Min(min, Vector3.Min(t.V0, Vector3.Min(t.V1, t.V2)));
                max = Vector3.Max(max, Vector3.Max(t.V0, Vector3.Max(t.V1, t.V2)));
            }

            if (count <= LeafSize)
            {
                var triStart = nextTriangle;
                for (int i = start; i < start + count; i++)
                {
                    ordered[nextTriangle++] = triangles[indices[i]];
                }

                nodes[nodeIndex] = new GpuBvhNode
                {
                    BoundsMin = min,
                    BoundsMax = max,
                    ChildA = triStart,
                    ChildB = -count - 1
                };
                return nodeIndex;
            }

            // Самая длинная ось по центроидам диапазона
            var centroidMin = new Vector3(float.MaxValue);
            var centroidMax = new Vector3(float.MinValue);
            for (int i = start; i < start + count; i++)
            {
                centroidMin = Vector3.Min(centroidMin, centroids[indices[i]]);
                centroidMax = Vector3.Max(centroidMax, centroids[indices[i]]);
            }

            var extent = centroidMax - centroidMin;
            var axis = 0;
            if (extent.Y > extent.X && extent.Y >= extent.Z) axis = 1;
            else if (extent.Z > extent.X && extent.Z > extent.Y) axis = 2;

            Array.Sort(indices, start, count, Comparer<int>.Create(
                (a, b) => centroids[a][axis].CompareTo(centroids[b][axis])));

            var half = count / 2;
            var left = BuildNode(start, half);
            var right = BuildNode(start + half, count - half);

            nodes[nodeIndex] = new GpuBvhNode
            {
                BoundsMin = min,
                BoundsMax = max,
                ChildA = left,
                ChildB = right
            };
            return nodeIndex;
        }

        BuildNode(0, triangles.Length);
        Array.Copy(ordered, triangles, triangles.Length);

        return nodes.ToArray();
    }
}
