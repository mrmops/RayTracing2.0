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
// Границы квантованы в 16 бит на координату относительно бокса сцены (GpuScene.Bounds,
// выгружается отдельным SSBO binding 9) — узел 24 байта вместо 32, меньше промахов кэша
// при обходе. Шейдер деквантует их обратно через boundsBuffer.
// Билд shaderc в проекте не знает 16-битных типов (u16vecN/uint16_t), поэтому координаты
// упакованы по две в uint: XY-слот = x | (y << 16), Z-слот = z в младших 16 битах.
// Квантование на CPU «наружу» (floor для min, ceil для max), поэтому восстановленный
// бокс всегда содержит настоящий — slab-тест не отсекает реальные пересечения.
// Внутренний узел: ChildA/ChildB — индексы дочерних узлов.
// Лист: ChildA — индекс первого треугольника, ChildB = -(количество) - 1 (отрицательный —
// признак листа). Треугольники листа лежат в массиве непрерывно — билдер их переупорядочивает.
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct GpuBvhNode
{
    public uint BoundsMinXY;  // x | (y << 16), по 16 бит на координату
    public uint BoundsMinZ;   // z в младших 16 битах
    public uint BoundsMaxXY;  // x | (y << 16)
    public uint BoundsMaxZ;   // z в младших 16 битах
    public int ChildA;
    public int ChildB;
}

// Бокс квантования границ BVH-узлов: вся треугольная геометрия сцены в него вписана.
// Разметка должна побайтово совпадать с двумя vec4 в shaders/shader.comp (std430):
// за каждым Vector3 — float-добивка слота.
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct GpuSceneBounds
{
    public Vector3 BoundsMin;
    private float _p0;
    public Vector3 BoundsMax;
    private float _p1;
}

// Вся геометрия сцены, готовая к выгрузке на GPU.
public class GpuSceneData
{
    public GpuSphere[] Spheres = Array.Empty<GpuSphere>();
    public GpuMaterial[] Materials = Array.Empty<GpuMaterial>();
    public GpuTriangle[] Triangles = Array.Empty<GpuTriangle>();
    public GpuBvhNode[] BvhNodes = Array.Empty<GpuBvhNode>();
    // Бокс квантования границ узлов; выгружается отдельным SSBO (binding 9).
    public GpuSceneBounds Bounds;
    public GpuTexture[] Textures = Array.Empty<GpuTexture>();
    public GpuLight[] Lights = Array.Empty<GpuLight>();
}

// Строит плоский BVH поверх массива треугольников. Разбиение — binned SAH по центроидам:
// на каждой оси диапазон центроидов делится на BinCount бинов, для каждой границы бинов
// считается стоимость (площадьCentroidBounds * количество), выбирается самая дешёвая;
// вырожденные случаи (пустая половина, бины не помогли) откатываются к медиане. SAH даёт
// на 20–40% меньше тестов пересечения на сложных сценах против медианного деления.
// Треугольники переупорядочиваются на месте, чтобы каждый лист ссылался на непрерывный
// диапазон — отдельный индексный массив не нужен. Границы узлов квантуются в 16 бит
// относительно бокса всей сцены (out bounds) — см. GpuBvhNode.
// Обход — итеративный (явный стек): SAH может дать вырожденно-глубокое дерево, и рекурсия
// на миллионах треугольников переполнила бы стек CPU.
public static class GpuBvhBuilder
{
    private const int LeafSize = 8;
    private const int BinCount = 16;
    private const ushort QuantMax = 65535;

    public static GpuBvhNode[] Build(GpuTriangle[] triangles, out GpuSceneBounds bounds)
    {
        bounds = default;
        if (triangles.Length == 0) return Array.Empty<GpuBvhNode>();

        // Бокс всей треугольной геометрии — он же бокс квантования границ узлов.
        var globalMin = new Vector3(float.MaxValue);
        var globalMax = new Vector3(float.MinValue);
        for (int i = 0; i < triangles.Length; i++)
        {
            var t = triangles[i];
            globalMin = Vector3.Min(globalMin, Vector3.Min(t.V0, Vector3.Min(t.V1, t.V2)));
            globalMax = Vector3.Max(globalMax, Vector3.Max(t.V0, Vector3.Max(t.V1, t.V2)));
        }

        // Вырожденная ось (плоская/линейная геометрия) — шаг квантования был бы нулём;
        // растягиваем бокс на единицу, квантование остаётся корректным.
        if (globalMax.X - globalMin.X <= 0f) globalMax.X = globalMin.X + 1f;
        if (globalMax.Y - globalMin.Y <= 0f) globalMax.Y = globalMin.Y + 1f;
        if (globalMax.Z - globalMin.Z <= 0f) globalMax.Z = globalMin.Z + 1f;
        bounds = new GpuSceneBounds { BoundsMin = globalMin, BoundsMax = globalMax };

        var stepX = (globalMax.X - globalMin.X) / QuantMax;
        var stepY = (globalMax.Y - globalMin.Y) / QuantMax;
        var stepZ = (globalMax.Z - globalMin.Z) / QuantMax;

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

        // Явный стек обхода построения: (индекс узла, начало диапазона, количество).
        // Слот корня резервируется сразу: у детей слот добавляет родитель, а у корня
        // родителя нет.
        var work = new Stack<(int nodeIndex, int start, int count)>();
        nodes.Add(default);
        work.Push((0, 0, triangles.Length));

        while (work.Count > 0)
        {
            var (nodeIndex, start, count) = work.Pop();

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

                // Слот листа уже зарезервирован родителем — пишем по индексу.
                nodes[nodeIndex] = Quantize(min, max, triStart, -count - 1,
                    globalMin, stepX, stepY, stepZ);
                continue;
            }

            var split = ChooseSplit(indices, start, count, centroids);

            var left = nodes.Count;
            nodes.Add(default);
            var right = nodes.Count;
            nodes.Add(default);

            nodes[nodeIndex] = Quantize(min, max, left, right, globalMin, stepX, stepY, stepZ);
            var half = split - start;
            work.Push((right, start + half, count - half));
            work.Push((left, start, half));
        }

        Array.Copy(ordered, triangles, triangles.Length);
        return nodes.ToArray();
    }

    // Binned SAH: сортирует диапазон по центроидам на самой длинной оси и возвращает
    // абсолютный индекс разбиения. Fallback — медиана (гарантирует прогресс рекурсии).
    private static int ChooseSplit(int[] indices, int start, int count, Vector3[] centroids)
    {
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

        var spanExtent = extent[axis];
        if (spanExtent <= 0f) return start + count / 2; // все центроиды совпали — медиана

        // Бины по центроидам: границы и накопленные центроидные боксы.
        var binMin = new Vector3[BinCount];
        var binMax = new Vector3[BinCount];
        var binCounts = new int[BinCount];
        for (int b = 0; b < BinCount; b++)
        {
            binMin[b] = new Vector3(float.MaxValue);
            binMax[b] = new Vector3(float.MinValue);
        }

        for (int i = start; i < start + count; i++)
        {
            var c = centroids[indices[i]];
            int b = Math.Min(BinCount - 1, (int)((c[axis] - centroidMin[axis]) / spanExtent * BinCount));
            binCounts[b]++;
            binMin[b] = Vector3.Min(binMin[b], c);
            binMax[b] = Vector3.Max(binMax[b], c);
        }

        // Префиксные/суффиксные суммы количества и площади центроидных боксов.
        // Стоимость разбиения перед границей бинов b: costLeft[b] + costRight[b].
        var prefixArea = new float[BinCount + 1];
        var prefixCount = new int[BinCount + 1];
        for (int b = 0; b < BinCount; b++)
        {
            prefixArea[b + 1] = prefixArea[b] + Area(binMin[b], binMax[b]);
            prefixCount[b + 1] = prefixCount[b] + binCounts[b];
        }

        // Суффикс: площадь/количество от бина b до конца.
        var bestSplit = -1;
        var bestCost = float.MaxValue;
        // Счётчики правой половины, идя справа налево от границы b.
        float suffixArea = 0f;
        int suffixCount = 0;
        // Границы между бинами: b = 1..BinCount-1 (левая часть — бины [0, b)).
        // Считаем suffixArea/suffixCount для бинов [b, BinCount) инкрементально.
        for (int b = BinCount - 1; b >= 1; b--)
        {
            suffixArea += Area(binMin[b], binMax[b]);
            suffixCount += binCounts[b];

            int leftCount = prefixCount[b];
            if (leftCount == 0 || suffixCount == 0) continue; // пустая половина — медиана
            int left = start + prefixCount[b]; // абсолютная граница (по бинам ≈ по порядку)

            // Точная граница: сколько элементов реально лежит слева от этой позиции.
            // Бины — непрерывные отрезки отсортированного диапазона, поэтому
            // prefixCount[b] и есть точное количество слева.
            var cost = prefixArea[b] * leftCount + suffixArea * suffixCount;
            if (cost < bestCost)
            {
                bestCost = cost;
                bestSplit = left;
            }
        }

        if (bestSplit < 0) return start + count / 2;

        // Медиана как страховка: если SAH не лучше честного деления пополам — берём медиану.
        var medianSplit = start + count / 2;
        var medianCost = MedianCost(indices, start, count, centroids, axis, medianSplit);
        return bestCost <= medianCost ? bestSplit : medianSplit;
    }

    private static float MedianCost(int[] indices, int start, int count, Vector3[] centroids,
        int axis, int split)
    {
        var leftMin = new Vector3(float.MaxValue);
        var leftMax = new Vector3(float.MinValue);
        for (int i = start; i < split; i++)
        {
            var c = centroids[indices[i]];
            leftMin = Vector3.Min(leftMin, c);
            leftMax = Vector3.Max(leftMax, c);
        }

        var rightMin = new Vector3(float.MaxValue);
        var rightMax = new Vector3(float.MinValue);
        for (int i = split; i < start + count; i++)
        {
            var c = centroids[indices[i]];
            rightMin = Vector3.Min(rightMin, c);
            rightMax = Vector3.Max(rightMax, c);
        }

        return Area(leftMin, leftMax) * (split - start) + Area(rightMin, rightMax) * (start + count - split);
    }

    // Площадь центроидного AABB — прокси стоимости обхода ветки.
    private static float Area(Vector3 min, Vector3 max)
    {
        if (max.X < min.X) return 0f; // пустой бин
        var d = max - min;
        return 2f * (d.X * d.Y + d.Y * d.Z + d.Z * d.X);
    }

    // Квантование границ «наружу»: floor для min, ceil для max — восстановленный
    // бокс всегда содержит настоящий, slab-тест в шейдере не теряет пересечения.
    private static GpuBvhNode Quantize(Vector3 min, Vector3 max, int childA, int childB,
        Vector3 globalMin, float stepX, float stepY, float stepZ)
    {
        return new GpuBvhNode
        {
            BoundsMinXY = PackXY(Quant(min.X, globalMin.X, stepX, false), Quant(min.Y, globalMin.Y, stepY, false)),
            BoundsMinZ = Quant(min.Z, globalMin.Z, stepZ, false),
            BoundsMaxXY = PackXY(Quant(max.X, globalMin.X, stepX, true), Quant(max.Y, globalMin.Y, stepY, true)),
            BoundsMaxZ = Quant(max.Z, globalMin.Z, stepZ, true),
            ChildA = childA,
            ChildB = childB
        };
    }

    private static ushort Quant(float v, float origin, float step, bool ceil)
    {
        var q = (v - origin) / step;
        int qi = ceil ? (int)MathF.Ceiling(q) : (int)MathF.Floor(q);
        return (ushort)Math.Clamp(qi, 0, QuantMax);
    }

    private static uint PackXY(ushort x, ushort y) => x | ((uint)y << 16);
}
