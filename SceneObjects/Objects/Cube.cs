using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using RayTracing2._0.Infostructure;
using RayTracing2._0.SceneObjects.Materials;
using RayTracing2._0.SceneObjects.Objects.Models;

namespace RayTracing2._0.SceneObjects.Objects;

public class Cube : ISceneObject
{
    private Vector3 _center;

    // An array rather than a List: the traversal walks it once per ray, and an array indexes
    // without going through a property and lays its elements out contiguously.
    private readonly Triangle[] _triangles;
    private readonly int _size;
    public TextureMaterial Material { get; }
    
    public Cube(TextureMaterial material, int size, Vector3 center)
    {
        Material = material;
        _center = center;
        _size = size;

        var vertexes = new List<Vector3>();
        for (int x = -1; x <= 1; x += 2)
        {
            for (int y = -1; y <= 1; y += 2)
            {
                for (int z = -1; z <= 1; z += 2)
                {
                    vertexes.Add(new Vector3(x, y, z) / 2 * size + center);
                }
            }
        }

        _triangles = CreateTriangle(vertexes).ToArray();
    }

    private List<Triangle> CreateTriangle(List<Vector3> vertexes)
    {
        const int index1 = 0;
        const int index2 = 1;
        const int index3 = 2;
        const int index4 = 3;
        const int index5 = 4;
        const int index6 = 5;
        const int index7 = 6;
        const int index8 = 7;

        var left = new Vector3(-1, 0, 0);
        var right = new Vector3(1, 0, 0);

        var top = new Vector3(0, 1, 0);
        var down = new Vector3(0, -1, 0);
        
        var forward = new Vector3(0, 0, 1);
        var backward = new Vector3(0, 0, -1);

        var topLeft = new Vector2(-1, 1);
        var topRight = new Vector2(1, 1);
        var bottomLeft = new Vector2(-1, -1);
        var bottomRight = new Vector2(1, -1);

        var vertex1 = vertexes[index1];
        var vertex2 = vertexes[index2];
        var vertex3 = vertexes[index3];
        var vertex4 = vertexes[index4];
        var vertex5 = vertexes[index5];
        var vertex6 = vertexes[index6];
        var vertex7 = vertexes[index7];
        var vertex8 = vertexes[index8];
        
        
        return new List<Triangle>()
        {
            // Left
            new(
                new TexturePoint(vertex1, topLeft), 
                new TexturePoint(vertex3, topRight),  
                new TexturePoint(vertex2, bottomLeft), 
                left, 
                Material
            ),
            new(
                new TexturePoint(vertex4, bottomRight), 
                new TexturePoint(vertex3, topRight),  
                new TexturePoint(vertex2, bottomLeft), 
                left, 
                Material
            ),
            
            // Top
            new(
                new TexturePoint(vertex3, topLeft), 
                new TexturePoint(vertex4, topRight),  
                new TexturePoint(vertex7, bottomLeft), 
                top, 
                Material
            ),
            new(
                new TexturePoint(vertex8, bottomRight), 
                new TexturePoint(vertex4, topRight),  
                new TexturePoint(vertex7, bottomLeft), 
                top, 
                Material
            ),
            
            // Right
            new(
                new TexturePoint(vertex7, topLeft), 
                new TexturePoint(vertex5, topRight),  
                new TexturePoint(vertex8, bottomLeft), 
                right, 
                Material
            ),
            new(
                new TexturePoint(vertex6, bottomRight), 
                new TexturePoint(vertex5, topRight),  
                new TexturePoint(vertex8, bottomLeft), 
                right, 
                Material
            ),
            
            // Down
            new(
                new TexturePoint(vertex5, topLeft), 
                new TexturePoint(vertex1, topRight),  
                new TexturePoint(vertex6, bottomLeft), 
                down, 
                Material
            ),
            new(
                new TexturePoint(vertex2, bottomRight), 
                new TexturePoint(vertex1, topRight),  
                new TexturePoint(vertex6, bottomLeft), 
                down, 
                Material
            ),
            
            // Forward
            new(
                new TexturePoint(vertex2, topLeft), 
                new TexturePoint(vertex4, topRight),  
                new TexturePoint(vertex6, bottomLeft), 
                forward, 
                Material
            ),
            new(
                new TexturePoint(vertex8, bottomRight), 
                new TexturePoint(vertex4, topRight),  
                new TexturePoint(vertex6, bottomLeft), 
                forward, 
                Material
            ),
            
            // Backward
            new(
                new TexturePoint(vertex1, topLeft), 
                new TexturePoint(vertex5, topRight),  
                new TexturePoint(vertex3, bottomLeft), 
                backward, 
                Material
            ),
            new(
                new TexturePoint(vertex7, bottomRight), 
                new TexturePoint(vertex5, topRight),  
                new TexturePoint(vertex3, bottomLeft), 
                backward, 
                Material
            ),
        };
    }

    // The bounding sphere this used to consult first could not reject anything: the test was
    // whether the infinite line meets the sphere, and the camera stands inside this cube - the
    // room the whole scene sits in - so the answer was always yes. It cost an iterator and a
    // LINQ Any() per ray to say so. Twelve triangles are cheap enough to walk directly.
    public IEnumerable<(float, IRenderObject)> FindIntersectedRayCoefficients(Ray ray)
    {
        foreach (var triangle in _triangles)
        {
            if (triangle.FindIntersectedRayCoefficients(ray, out var t))
            {
                yield return (t, triangle);
            }
        }
    }

    // Nearest hit without going through the enumerator above, which is what the default
    // implementation on ISceneObject did. Same twelve triangles, no allocation, and the
    // interval shrinks as it goes so a later triangle behind an earlier one is dropped on a
    // comparison rather than found and thrown away by the caller.
    public bool TryGetClosestIntersection(Ray ray, float tMin, float tMax, out float t, out IRenderObject? hit)
    {
        t = tMax;
        hit = null;

        foreach (var triangle in _triangles)
        {
            if (triangle.FindIntersectedRayCoefficients(ray, out var hitLength) && hitLength > tMin && hitLength < t)
            {
                t = hitLength;
                hit = triangle;
            }
        }

        return hit != null;
    }

    // A blocked segment is a blocked segment: the first triangle in the way ends the search,
    // where the nearest-hit version has to look at all twelve.
    public bool IsIntersected(Ray ray, float tMin, float tMax)
    {
        foreach (var triangle in _triangles)
        {
            if (triangle.FindIntersectedRayCoefficients(ray, out var t) && t > tMin && t < tMax)
            {
                return true;
            }
        }

        return false;
    }

    public Bounds GetBounds()
    {
        var half = _size / 2f;
        return new Bounds(_center - new Vector3(half), _center + new Vector3(half));
    }

    // Выгружает 12 треугольников куба в плоский массив для GPU-рендера (compute-шейдер).
    // Грани плоские, поэтому нормаль одна на треугольник.
    public void ExportTriangles(List<GpuTriangle> output, int materialIndex)
    {
        foreach (var triangle in _triangles)
        {
            output.Add(new GpuTriangle
            {
                V0 = triangle.SideA.Location,
                V1 = triangle.SideB.Location,
                V2 = triangle.SideC.Location,
                N0 = triangle.PlaneNormal,
                N1 = triangle.PlaneNormal,
                N2 = triangle.PlaneNormal,
                TU0 = triangle.SideA.TextureCoordinates.X,
                TV0 = triangle.SideA.TextureCoordinates.Y,
                TU1 = triangle.SideB.TextureCoordinates.X,
                TV1 = triangle.SideB.TextureCoordinates.Y,
                TU2 = triangle.SideC.TextureCoordinates.X,
                TV2 = triangle.SideC.TextureCoordinates.Y,
                MaterialIndex = materialIndex
            });
        }
    }

    /*private Vector3 NewRandomNormal(Vector3 normal)
    {
        var x = random.NextDouble() - 0.5;
        var y = random.NextDouble() - 0.5;
        var z = random.NextDouble() - 0.5;

        return (normal + new Vector3(x, y, z)).Normalized();
    }*/
}