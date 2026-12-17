using Autodesk.Revit.DB;
using ClaudeSkydive.Holo;

namespace ClaudeSkydive.Revit;

/// <summary>
/// Turns Revit elements into <see cref="ElementMeshBuilder"/>s (metres, absolute) and meta. Revit API
/// thread only. One instance per export, since it caches material colours.
/// </summary>
internal sealed class RevitGeometry
{
    private readonly Document _doc;
    private readonly View _view;
    private readonly Options _options;
    private readonly Dictionary<long, Rgba?> _materials = new();
    private readonly Dictionary<long, Rgba?> _styles = new();

    public RevitGeometry(Document doc, View view)
    {
        _doc = doc;
        _view = view;
        _options = new Options { View = view, ComputeReferences = false, IncludeNonVisibleObjects = false };
    }

    /// <summary>Model elements only: no annotation, no view-specific (detail) elements, no cameras or section boxes.</summary>
    public static bool IsModel(Element e)
    {
        if (e.ViewSpecific) return false;
        var c = e.Category;
        if (c is null || c.CategoryType != CategoryType.Model) return false;
        var bic = c.BuiltInCategory;
        return bic != BuiltInCategory.OST_Cameras && bic != BuiltInCategory.OST_SectionBox;
    }

    /// <summary>The element's box in this view, in metres (empty if it has none).</summary>
    public Holo.Bounds BoxOf(Element e)
    {
        var b = new Holo.Bounds();
        var bb = e.get_BoundingBox(_view);
        if (bb is null) return b;
        b.Add(Vec3.FromFeet(bb.Min.X, bb.Min.Y, bb.Min.Z));
        b.Add(Vec3.FromFeet(bb.Max.X, bb.Max.Y, bb.Max.Z));
        return b;
    }

    public ElementMeshBuilder Triangles(Element e)
    {
        var builder = new ElementMeshBuilder();
        var geometry = e.get_Geometry(_options);
        if (geometry is null) return builder;
        var fallback = CategoryColor(e.Category) ?? Rgba.Neutral;
        Walk(geometry, _doc, builder, fallback, 0);
        return builder;
    }

    public HoloMeta Meta(int rev, Element e)
    {
        string name;
        try { name = e.Name ?? ""; } catch (Exception) { name = ""; }
        return new HoloMeta(rev, Ids.ToLong(e.Id), e.Category?.Name ?? "", name, LevelName(e));
    }

    private void Walk(GeometryElement geometry, Document doc, ElementMeshBuilder builder, Rgba fallback, int depth)
    {
        if (depth > 8) return;
        foreach (var o in geometry)
        {
            switch (o)
            {
                case Solid s:
                    if (s.Faces.IsEmpty) break;
                    var solidStyle = StyleColor(doc, o.GraphicsStyleId);
                    foreach (Face f in s.Faces)
                    {
                        Autodesk.Revit.DB.Mesh? fm;
                        try { fm = f.Triangulate(); } catch (Exception) { continue; } // a bad face must not lose the element
                        if (fm is null) continue;
                        AddMesh(builder, fm, MaterialColor(doc, f.MaterialElementId) ?? solidStyle ?? fallback);
                    }
                    break;
                case Autodesk.Revit.DB.Mesh m:
                    AddMesh(builder, m, MaterialColor(doc, m.MaterialElementId) ?? StyleColor(doc, o.GraphicsStyleId) ?? fallback);
                    break;
                case GeometryInstance gi:
                    var inner = gi.GetInstanceGeometry(); // already in model coordinates
                    if (inner is null) break;
                    Document innerDoc;
                    try { innerDoc = gi.GetDocument() ?? doc; } catch (Exception) { innerDoc = doc; } // linked models carry their own materials
                    Walk(inner, innerDoc, builder, fallback, depth + 1);
                    break;
                case GeometryElement ge:
                    Walk(ge, doc, builder, fallback, depth + 1);
                    break;
                // curves, points, polylines: nothing to show as a surface
            }
        }
    }

    private static void AddMesh(ElementMeshBuilder builder, Autodesk.Revit.DB.Mesh m, Rgba color)
    {
        var n = m.NumTriangles;
        if (n == 0) return;
        var src = m.Vertices;
        var verts = new Vec3[src.Count];
        for (var k = 0; k < verts.Length; k++) verts[k] = Vec3.FromFeet(src[k].X, src[k].Y, src[k].Z);
        var idx = new int[n * 3];
        for (var t = 0; t < n; t++)
        {
            var tri = m.get_Triangle(t);
            idx[3 * t] = (int)tri.get_Index(0);
            idx[3 * t + 1] = (int)tri.get_Index(1);
            idx[3 * t + 2] = (int)tri.get_Index(2);
        }
        builder.AddMesh(color, verts, idx);
    }

    private bool IsMain(Document doc) => ReferenceEquals(doc, _doc) || doc.Equals(_doc);

    private Rgba? MaterialColor(Document doc, ElementId id)
    {
        if (id is null || id == ElementId.InvalidElementId) return null;
        var main = IsMain(doc);
        var key = Ids.ToLong(id);
        if (main && _materials.TryGetValue(key, out var cached)) return cached;
        var c = Of(doc.GetElement(id) as Material);
        if (main) _materials[key] = c;
        return c;
    }

    private Rgba? StyleColor(Document doc, ElementId id)
    {
        if (id is null || id == ElementId.InvalidElementId) return null;
        var main = IsMain(doc);
        var key = Ids.ToLong(id);
        if (main && _styles.TryGetValue(key, out var cached)) return cached;
        var c = CategoryColor((doc.GetElement(id) as GraphicsStyle)?.GraphicsStyleCategory);
        if (main) _styles[key] = c;
        return c;
    }

    private static Rgba? CategoryColor(Category? c)
    {
        if (c is null) return null;
        try { return Of(c.Material) ?? (c.Parent is { } p ? Of(p.Material) : null); }
        catch (Exception) { return null; }
    }

    private static Rgba? Of(Material? m)
    {
        if (m is null) return null;
        var c = m.Color;
        if (c is null || !c.IsValid) return null;
        return Rgba.FromRevit(c.Red, c.Green, c.Blue, m.Transparency);
    }

    private string LevelName(Element e)
    {
        try
        {
            var id = e.LevelId;
            if (id is null || id == ElementId.InvalidElementId)
            {
                foreach (var bip in new[] { BuiltInParameter.FAMILY_LEVEL_PARAM, BuiltInParameter.SCHEDULE_LEVEL_PARAM, BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM })
                {
                    var p = e.get_Parameter(bip);
                    if (p is not null && p.StorageType == StorageType.ElementId && p.AsElementId() is { } pid && pid != ElementId.InvalidElementId)
                    {
                        id = pid;
                        break;
                    }
                }
            }
            return id is not null && id != ElementId.InvalidElementId && _doc.GetElement(id) is Level l ? l.Name : "";
        }
        catch (Exception) { return ""; }
    }
}
