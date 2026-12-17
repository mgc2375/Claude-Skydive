using Autodesk.Revit.DB;

namespace ClaudeSkydive.Revit;

/// <summary>Element ids on the wire are longs. Revit 2023 has only int ids; 2024+ has long ids (Value).</summary>
internal static class Ids
{
#if REVIT2023
    public static long ToLong(ElementId id) => id.IntegerValue;

    public static ElementId? FromLong(long v) => v is >= int.MinValue and <= int.MaxValue ? new ElementId((int)v) : null;
#else
    public static long ToLong(ElementId id) => id.Value;

    public static ElementId? FromLong(long v) => new ElementId(v);
#endif
}
