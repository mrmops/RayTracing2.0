namespace RayTracing2._0.SceneObjects.Materials.Models;

// A value type, not a record class. MaterialData around it is already a record struct, so
// every material evaluation - and there is one per hit, plus one per texture fetch on a mesh -
// allocated a small object on the heap purely to carry four numbers that then got copied into
// a struct anyway.
//
// Floats, not doubles. Everything these numbers meet is float already: the geometry, the
// colours, the texture channels they are decoded from. Holding them at double width bought no
// precision that survived the next multiplication and forced a widening and a narrowing around
// every use, including the Phong exponent, which lands in a pow call per light per hit.
public record struct MaterialParameters
(
    float ReflectCoefficient,
    float SpecularCoefficient,
    float RefractiveCoefficient,
    float AbsorptionCoefficient
);
